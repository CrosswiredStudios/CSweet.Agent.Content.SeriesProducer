using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SeriesProducer;

internal sealed record StudioPlan(Guid Choice,string Reviewer,string Brief,Evidence Evidence,
    string[]? Board=null,Guid? Accepted=null,string? Hold=null,bool Complete=false,
    string? Findings=null,int Recovery=0,string? Repair=null,Guid? Inspected=null,bool NeedsReview=false,string[]? Feedback=null,
    Guid? ReviewJob=null,string? ReviewHash=null);

public sealed partial class SeriesProducer
{
    private const string Storyboard="generative-art.storyboard.v1";
    private sealed record ShotList(string[] Shots);
    private static string PlanText(Episode e) =>
        Board(e)+"\n\n"+ReviewStatus(e)+"\n\n## Artist storyboard · vertical · 24 s\n\n"+
        string.Join("\n\n",e.Studio!.Board!.Select((x,i)=>$"{i+1}. {x}"))+
        "\n\nLocal sound effects, four infographic labels, visual checks and two private caption tracks. "+
        "Allow one corrective render within this brief. Nothing will be published.";
    private static string PlanKey(Episode e) => Hash(PlanText(e));
    private static string StudioStatus(Episode e)
    {
        var team=e.Studio!;
        if (team.Hold!=null) return $"{e.Code} · Held for review. {team.Hold}";
        if (team.Complete) return $"{e.Code} · Private previews delivered. {team.Findings}";
        if (team.Accepted!=null) return $"{e.Code} · Producing private previews.";
        if (team.Board==null) return Describe(e);
        return PlanText(e)+$"\n\nProduce {e.Code} {PlanKey(e)}";
    }

    private async Task<string> Develop(Session s,AgentOperatingState<Episode>? current,
        Week week,string key,int day,string reviewer,CancellationToken ct)
    {
        if(current!=null) return current.Payload.Studio==null ? Describe(current.Payload) : StudioStatus(current.Payload);
        var pitch=week.Ideas[day];
        var evidenceKey=s.Owner.Key(key)+".evidence";
        var stored=await s.Platform.ReadOperatingStateAsync<Evidence>(evidenceKey,ct);
        var evidence=stored?.Payload ?? (await Store(s.Platform,evidenceKey,await Research(s,pitch,ct),null,"evidence",ct)).Payload;
        var facts="Verified source notes · "+evidence.Notes+" Corroboration · "+evidence.Corroboration;
        var script=await Compose(s,new {week.Show,week.Brief,topic=pitch.Title,notes=evidence.Notes},ct,true);
        var e=new Episode(key,1,week.Show,week.Start.AddDays(day),pitch,evidence.Source,facts,script,
            s.Message.Id,s.Message.Sequence,[],Studio:new(s.Message.Id,reviewer,week.Brief,evidence));
        await WatchEpisode(s.Platform,new(s.Owner,key),true,ct);
        var state=await Store(s.Platform,s.Owner.Key(key),e,null,"develop",ct);
        return await RequestReview(s,state,["",reviewer],ct);
    }

    private async Task ContinueStudio(AgentRuntimeContext context,Owner owner,
        AgentOperatingState<Episode> state,CancellationToken ct)
    {
        var e=state.Payload;
        var team=e.Studio!;
        var platform=context.Platform;
        var key=owner.Key(e.Key);
        if(team.Hold!=null || team.Complete)
        {
            var notice=await platform.Communication.SendMessageAsync(owner.Chat,StudioStatus(e),Array.Empty<Guid>(),
                $"studio-end:{team.Choice:N}:{e.Code}",ct);
            if(notice.ChatId==owner.Chat && notice.SenderOrganizationUserId==owner.Self)
                await WatchEpisode(platform,new(owner,e.Key),false,ct);
            return;
        }
        var history=await platform.Communication.ReadChatAsync(owner.Chat,ct);
        var origin=history.Messages.SingleOrDefault(m=>m.ChatId==owner.Chat && m.Id==(team.Accepted ?? team.Choice)
            && m.SenderOrganizationUserId==owner.Ceo && m.SenderEmployeeType=="Human");
        if(origin==null) return;
        var s=new Session(owner,context,null,origin);
        if(team.Accepted!=null)
        {
            if(origin.Content.Trim().Equals($"Produce {e.Code} {PlanKey(e)}",StringComparison.OrdinalIgnoreCase))
                await ProduceStudio(s,state,ct);
            return;
        }
        if(team.Board!=null)
        {
            await platform.Communication.SendMessageAsync(owner.Chat,StudioStatus(e),Array.Empty<Guid>(),
                $"studio-plan:{team.Choice:N}:{e.Code}",ct);
            return;
        }
        if(e.Check?.Delegation==null)
        {
            await RequestReview(s,state,["",team.Reviewer],ct);
            return;
        }
        state=await ReadReview(s,state,ct);
        e=state.Payload;
        if(e.Check!.Clear==null) return;
        if(e.Check.Clear==false)
        {
            if(e.Version>=3)
            {
                await HoldStudio(s,state,"Editorial revision limit reached. "+e.Check.Reason,ct);
                return;
            }
            string[] feedback=[..team.Feedback ?? [],e.Check.Reason!];
            var revised=await Compose(s,new {e.Show,team.Brief,topic=e.Pitch.Title,notes=team.Evidence.Notes,
                previous=e.Script,feedback},ct,true);
            state=await Store(platform,key,e with {Script=revised,Version=e.Version+1,Check=null,Studio=team with {Feedback=feedback}},
                state.Revision,"rewrite."+e.Code,ct);
            await RequestReview(s,state,["",team.Reviewer],ct);
            return;
        }
        var response=await platform.InvokeAsync<object,ShotList>(Storyboard,new {
            brief=team.Brief, lesson=team.Evidence.Notes, shots=e.Script.Shots.Select(x=>x.Visual).ToArray(),
            idempotencyKey=$"board:{team.Choice:N}:{e.Code}:{Hash(Packet(e))}" },ct);
        if(response.Shots is not {Length:4} || response.Shots.Any(x=>!Line(x,450)))
            throw new Guidance("The storyboard provider did not supply four valid prompts.");
        state=await Store(platform,key,e with { Studio=team with {Board=response.Shots} },state.Revision,"board."+e.Code,ct);
        await ContinueStudio(context,owner,state,ct);
    }

    private async Task<string> Commission(Session s,AgentOperatingState<Episode> state,string code,string digest,CancellationToken ct)
    {
        var e=state.Payload;
        var team=e.Studio!;
        if(team.Accepted!=null || team.Hold!=null) return StudioStatus(e);
        if(e.Code!=code || e.Check?.Clear!=true || team.Board==null || digest!=PlanKey(e) ||
            s.Message.Sequence<=e.Sequence || !s.Message.Content.Trim().Equals($"Produce {code} {digest}",StringComparison.OrdinalIgnoreCase))
            return "Approval must match the exact current reviewed storyboard.";
        state=await Store(s.Platform,s.Owner.Key(e.Key),e with {Studio=team with {Accepted=s.Message.Id},
            Sequence=s.Message.Sequence,Educator="Private production only"},state.Revision,"commission."+digest,ct);
        await ContinueStudio(s.Context,s.Owner,state,ct);
        return "Private production approved. The team will check the generated master and return both captioned previews.";
    }

    private async Task HoldStudio(Session s,AgentOperatingState<Episode> state,string reason,CancellationToken ct)
    {
        var e=state.Payload;
        state=await Store(s.Platform,s.Owner.Key(e.Key),e with {Studio=e.Studio! with {Hold=reason}},state.Revision,"hold."+e.Code,ct);
        await ContinueStudio(s.Context,s.Owner,state,ct);
    }
}
