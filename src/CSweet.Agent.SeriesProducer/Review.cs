using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SeriesProducer;

internal sealed record EditorialCheck(Guid Request, Guid Reviewer, string Name,
    Guid? Delegation = null, Guid? Source = null, bool? Clear = null, string? Reason = null);

public sealed partial class SeriesProducer
{
    private static string Packet(Episode e) => "Editorial review v1\n" + Board(e);
    private const int ReasonLimit = 500;
    private static string Header(string packet,string verdict) => $"Editorial v1 {Hash(packet)} {verdict}";
    private static string ReviewRequirements(string packet) =>
        "Review this lesson against the supplied facts, audience and safety criteria. " +
        "Complete the delegation with exactly two lines separated by LF. Copy one of these first lines exactly. " +
        "If clear use \"" + Header(packet,"clear") + "\". If changes are needed use \"" + Header(packet,"revise") +
        $"\". Line two must be a nonblank reason of at most {ReasonLimit} characters without control characters. " +
        "Do not include quotes, markup or extra lines. Neither decision authorizes publication.";

    private static string ReviewStatus(Episode e) => e.Check switch
    {
        null => $"Review {e.Code} | exact reviewer employee name   or   Review {e.Code} | human | signed review note",
        { Clear:true } c => $"Editorial check passed · {c.Name} · {c.Reason}",
        { Clear:false } c => $"Revision required · {c.Name} · {c.Reason}",
        { Delegation:null } c => $"Confirm the pending review with Review {e.Code} | {c.Name}",
        _ => $"Awaiting {e.Check.Name}. Use Show {e.Code} to retrieve the editorial decision."
    };

    private static async Task<string> RequestReview(Session s, AgentOperatingState<Episode> state,
        string[] parts, CancellationToken token)
    {
        var e = state.Payload;
        var key = s.Owner.Key(e.Key);
        var p = s.Platform;
        if (e.Check is { Clear:not null } or { Delegation:not null }) return ReviewStatus(e);
        if (e.Check == null && parts.Length == 3 && parts[1].Equals("human",StringComparison.OrdinalIgnoreCase)
            && Line(parts[2],500))
        {
            var attested = new EditorialCheck(s.Message.Id,s.Owner.Ceo,"Owner-recorded human review",Clear:true,Reason:parts[2]);
            return Describe((await Store(p,key,e with { Check=attested,Sequence=s.Message.Sequence },
                state.Revision,$"attest.{s.Message.Id:N}",token)).Payload);
        }
        if (parts.Length != 2 || !Line(parts[1],150)) return ReviewStatus(e);
        var people = (await p.ReadOrganizationSnapshotAsync(token)).People.Where(x =>
            x.IsActive && x.EmployeeType=="Agent" && x.Id!=s.Owner.Self && x.AgentInstallationId.HasValue &&
            x.DisplayName.Equals(parts[1],StringComparison.OrdinalIgnoreCase)).ToArray();
        if (people.Length!=1 || e.Check!=null && people[0].Id!=e.Check.Reviewer)
            return "Choose one other active reviewer by their exact employee name. Revise to change an existing assignment.";
        var packet = Packet(e);
        if (packet.Length > 4000) return "Shorten the script or notes for tracked editorial review.";
        var request=e.Studio==null ? s.Message.Id : Guid.ParseExact(Hash($"{s.Message.Id:N}/{e.Code}/review")[..32],"N");
        var check = e.Check ?? new EditorialCheck(request,people[0].Id,people[0].DisplayName);
        // Reserve this decision before sending anything. A lost response reuses both effect identities.
        if (e.Check==null)
        {
            e=e with { Check=check,Sequence=s.Message.Sequence };
            state=await Store(p,key,e,state.Revision,$"review.{check.Request:N}",token);
        }
        var source=await p.Communication.SendMessageAsync(s.Owner.Chat,packet,Array.Empty<Guid>(),
            $"review-packet:{check.Request:N}",token);
        if (source.Id==Guid.Empty || source.ChatId!=s.Owner.Chat || source.SenderOrganizationUserId!=s.Owner.Self ||
            source.Content!=packet) return "Could not confirm the exact review packet.";
        var d=await p.Delegation.DelegateWithTrackingAsync(new(check.Reviewer,packet,
            ReviewRequirements(packet),
            s.Owner.Chat,source.Id,$"series-review:{check.Request:N}",[s.Owner.Ceo]),token);
        check=check with { Delegation=d.Id,Source=source.Id };
        if (!Matches(s.Owner,e,check,d)) return "The review assignment could not be confirmed.";
        var result=await Store(p,key,e with {Check=check},state.Revision,$"assigned.{check.Request:N}",token);
        return ReviewStatus(result.Payload);
    }

    private static bool Matches(Owner owner,Episode e,EditorialCheck check,DelegationSnapshot d) =>
        d.Id!=Guid.Empty && d.Id==check.Delegation && d.CoordinatorId==owner.Self && d.RecipientId==check.Reviewer &&
        d.SourceConversationId==owner.Chat && d.SourceMessageId==check.Source && d.Instruction==Packet(e) && !d.TrackingCancelled;

    private static async Task<AgentOperatingState<Episode>> ReadReview(Session s, AgentOperatingState<Episode> state,
        CancellationToken token)
    {
        var e=state.Payload;
        if (e.Check is not { Delegation:Guid id,Clear:null } check) return state;
        var d=(await s.Platform.Delegation.ReadAsync(new(id),token)).SingleOrDefault();
        if (d==null || !Matches(s.Owner,e,check,d)) throw new Guidance("Cannot verify the assigned reviewer. Hold production.");
        if ((d.ExecutionStatus ?? d.Status) is "Declined" or "AttentionRequired" or "Blocked" or "AwaitingClarification")
            throw new Guidance("Review needs attention. Check the tracked work, then revise to request a fresh review.");
        if ((d.ExecutionStatus ?? d.Status) is not ("ResultReady" or "Completed")) return state;
        var reports=d.Updates.Where(x=>x.Kind=="Completed" && x.DelegationId==id && x.WorkItemId==d.WorkItemId).ToArray();
        var packet=Packet(e);
        if (reports.Length!=1 || reports[0].Summary.Split('\n') is not [var header,var reason] ||
            !Line(reason,ReasonLimit) || header!=Header(packet,"clear") && header!=Header(packet,"revise"))
            throw new Guidance("The review does not match this script. Hold production and request a fresh review. " + ReviewRequirements(packet));
        check=check with {Clear=header.EndsWith(" clear",StringComparison.Ordinal),Reason=reason};
        return await Store(s.Platform,s.Owner.Key(e.Key),e with {Check=check,Sequence=s.Message.Sequence},
            state.Revision,$"verdict.{id:N}",token);
    }

    public override async Task<string> SummarizeDelegationUpdateAsync(DelegationSnapshot d,TrackingUpdate update,
        AgentRuntimeContext context,CancellationToken token)
    {
        // The SDK consumes tracking events before HandleEventAsync. Read the authoritative report
        // while it is still pending, with the attention callback as restart recovery.
        if(update.Kind=="Completed" && update.DelegationId==d.Id && d.Instruction.StartsWith("Editorial review v1\n",StringComparison.Ordinal))
        {
            await Reconcile(context,null,token,d.Id);
            return $"{d.RecipientName} completed editorial review. Use Show with the episode code for the verdict.";
        }
        return $"{d.RecipientName} · {update.Kind} · {update.Summary[..Math.Min(800,update.Summary.Length)]}";
    }
}
