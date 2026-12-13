using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SeriesProducer;

internal sealed record Cut(string Channel, Guid Request, Guid Provider, Guid Operation,
    Guid? Job = null, MediaJobAsset? File = null, string? Failure = null, bool Delivered = false,
    string? Account = null, string? Review = null, Guid? Approval = null, Guid? ChecklistId = null,
    string? OwnerLink = null, Guid? Receipt = null, long PreviewSequence = 0, int Attempts = 0,
    CaptionCue[]? Cues = null, string? Handoff = null);

internal sealed record Episode(string Key, int Version, string Show, DateOnly Date, Pitch Pitch,
    string Source, string Facts, Script Script, Guid ScriptMessage, long Sequence, Cut[] Cuts,
    string? Educator = null, Guid? Master = null, string? MasterHash = null, EditorialCheck? Check = null, StudioPlan? Studio=null)
{
    public string Code => $"{Key}.{Version}";
    public bool Busy => Cuts.Any(c => !c.Delivered);
    public Episode Replace(Cut cut) => this with
    {
        Cuts = Cuts.Select(x => x.Channel == cut.Channel ? cut : x).ToArray()
    };
}

public sealed partial class SeriesProducer : CSweetAgentBase
{
    public override string AgentId => "com.csweet.series-producer";
    public override string Version => "0.3.1";
    private const string Kids = "youtube", Adults = "tiktok", Master = "master";
    private const string Guide = """
        Plan a week privately with your Series Producer. Start with
        Week | Show name | yyyy-MM-dd | audience, subject, style and constraints
        Develop DAY | reviewer employee name — approve a topic for research, review and storyboarding
        Produce CODE PLANHASH — approve that private audio render, visual checks, one recovery and both cuts
        Or supply your own evidence with Script DAY | source URL | verified notes
        Use the episode code including its revision for commands.
        Review CODE | reviewer employee name   or   Review CODE | human | reviewed findings
        Show CODE · Revise CODE | feedback · Brief CODE (copy to your artist) · Export CODE
        Render CODE | educator review — authorize one local four-shot master
        Finish CODE | educator review — use that master or attach a cleared 24-second video for two local caption edits
        Approve CODE youtube | @account | rights and final review note
        Approve CODE tiktok | @account | rights and final review note
        Posted CODE youtube | post URL · Posted CODE tiktok | post URL
        Question CODE tiktok | de-identified adult question
        Nothing is published or sent to viewers. Use the destination app to publish and moderate.
        """;

    protected override AgentConfigurationBuilder Configure(AgentConfigurationBuilder builder) => builder
        .LlmProvider("llmProviderId", "Reasoning service", required: true)
        .LlmModel("llmModel", "Reasoning model", "llmProviderId", required: true);

    protected override Task<AgentWorkResult> ExecuteCapabilityCoreAsync(AgentCapabilityRequest request,
        AgentRuntimeContext context, CancellationToken cancellationToken) =>
        Task.FromResult(request.Capability == "assistant.converse.v1"
            ? AgentWorkResult.Success(new { message = Guide }) : AgentWorkResult.Failure("Unknown capability."));

    // Quoted viewer text and editorial notes must never be interpreted as delegation instructions.
    public override Task<DelegationIntent> ClassifyDelegationIntentAsync(CommunicationMessageReceivedEvent incoming,
        AgentRuntimeContext context, CancellationToken token) =>
        Task.FromResult(new DelegationIntent("Other", null, null, null, null));

    private sealed record Owner(Guid Chat, Guid Ceo, Guid Self)
    {
        public string Key(string code) => $"show.{Chat:N}.{Ceo:N}.{code}";
    }

    private sealed record Session(Owner Owner, AgentRuntimeContext Context, CommunicationMessageReceivedEvent? Turn,
        CommunicationMessage Message)
    {
        public PlatformCapabilityClient Platform => Context.Platform;
    }

    private static async Task<bool> Authorized(Owner owner, AgentRuntimeContext context, CancellationToken ct)
    {
        if (!Guid.TryParse(context.Identity?.EmployeeId, out var self) || owner.Self != self ||
            !Guid.TryParse(context.BusinessId, out var business)) return false;
        var hub = await context.Platform.Communication.ReadHubAsync(ct);
        var chat = hub.Chats.SingleOrDefault(x => x.Id == owner.Chat);
        if (hub.IsReadOnlyPerspective || hub.CurrentOrganizationUserId != self ||
            chat is not { IsDirect:true, IsPrivate:true } || chat.Participants.Count != 2 ||
            !chat.Participants.Any(p => p.OrganizationUserId == self) ||
            !chat.Participants.Any(p => p.OrganizationUserId == owner.Ceo && p.EmployeeType == "Human")) return false;
        var org = await context.Platform.ReadOrganizationSnapshotAsync(ct);
        return org.OrganizationId == business && org.People.Any(x => x.Id == owner.Ceo && x.IsActive &&
            x.EmployeeType == "Human" && x.RoleId != null && org.Roles.Any(r => r.Id == x.RoleId && r.Name == "CEO"));
    }

    private static Task<AgentOperatingState<T>> Store<T>(PlatformCapabilityClient platform, string key,
        T value, long? revision, string change, CancellationToken ct) =>
        platform.WriteOperatingStateAsync(new WriteAgentOperatingStateRequest<T>(key, "series." + typeof(T).Name,
            1, "Active", new Dictionary<string,string>(), [], change, [], Guid.Empty, value, revision,
            AgentOperatingStateKey.Create("series.write", new { key, change, revision })), ct);

    public override async Task HandleEventAsync(AgentEventEnvelope envelope, AgentRuntimeContext context, CancellationToken ct)
    {
        if (envelope.EventType == WorkstreamEventNames.MediaJobCompletedV1)
        {
            if (DeserializePayload<GenericResourceEvent>(envelope.Data) is { AggregateType:"MediaJob" } wake &&
                wake.AggregateId != Guid.Empty)
                await Reconcile(context, wake.AggregateId, ct);
            return;
        }
        if (envelope.EventType != CommunicationEvents.MessageReceived)
        {
            await base.HandleEventAsync(envelope, context, ct);
            return;
        }
        var turn = DeserializePayload<CommunicationMessageReceivedEvent>(envelope.Data);
        if (turn == null || turn.TurnId == Guid.Empty || !Guid.TryParse(turn.ConversationId, out var chat)) return;
        await using var stream = context.CreateTurnStream(turn.ConversationId, turn.TurnId, turn.Attempt, "Restricted");
        string response;
        try
        {
            if (turn.MessageId == Guid.Empty || !Guid.TryParse(context.Identity?.EmployeeId, out var self) ||
                !Guid.TryParse(turn.Context?.GetValueOrDefault(CommunicationMessageContextKeys.SenderOrganizationUserId), out var ceo) ||
                !await Authorized(new(chat, ceo, self), context, ct))
                throw new Guidance("Use a private direct conversation with the current human CEO.");
            var history = await context.Platform.Communication.ReadChatAsync(chat, ct);
            var message = history.Messages.SingleOrDefault(x => x.Id == turn.MessageId && x.ChatId == chat &&
                x.SenderOrganizationUserId == ceo && x.SenderEmployeeType == "Human");
            if (message == null) throw new Guidance("I could not verify the original message. Please resend it here.");
            response = await Answer(new(new(chat, ceo, self), context, turn, message), ct);
        }
        catch (Guidance e) { response = e.Message; }
        catch (AgentModelJsonException e) { response = "Check the brief or reasoning model after one correction. " + e.Problem; }
        catch (PlatformCapabilityException e)
        {
            response = $"Could not confirm {e.Capability} ({e.Code}). Check the grant or operation and use Show with the episode code to recover.";
        }
        await stream.CommitAsync(response, ct);
    }

    private static bool Https(string text, out Uri? uri) => Uri.TryCreate(text, UriKind.Absolute, out uri) &&
        Line(text, 500) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.IsDefaultPort;

    private async Task<string> Answer(Session s, CancellationToken ct)
    {
        var msg = s.Message;
        var parts = msg.Content.Trim().Split('|', StringSplitOptions.TrimEntries);
        var words = parts[0].ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = words.FirstOrDefault();
        if (verb == "week" && words.Length == 1 && parts.Length == 4)
        {
            if (!Line(parts[1], 80) || !Line(parts[3], 600) ||
                !DateOnly.TryParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                || start > DateOnly.MaxValue.AddDays(-6)) throw new Guidance(Guide);
            var code = msg.Id.ToString("N")[..12];
            var key = s.Owner.Key(code);
            var week = (await s.Platform.ReadOperatingStateAsync<Week>(key, ct))?.Payload;
            if (week == null)
            {
                var slate = await PitchWeek(s, parts[1], parts[3], ct);
                week = (await Store(s.Platform, key, new Week(msg.Id, parts[1], start, parts[3], slate.Ideas),
                    null, "slate", ct)).Payload;
            }
            if (week.Source != msg.Id) throw new Guidance("Please start a new week with a fresh message.");
            return Plan(code, week) + $"\n\nExport {code} saves the slate to Documents.";
        }
        if (words.Length < 2 || words.Length > 3) return Guide;
        var match = Regex.Match(words[1], @"^([a-f0-9]{12})(?:-([1-7])(?:\.([1-9][0-9]*))?)?\z");
        if (!match.Success) return Guide;
        var slateCode = match.Groups[1].Value;
        var weekData = (await s.Platform.ReadOperatingStateAsync<Week>(s.Owner.Key(slateCode), ct))?.Payload
            ?? throw new Guidance("That week is unavailable in this conversation. Check the code.");
        if (!match.Groups[2].Success)
        {
            if (parts.Length != 1 || words.Length != 2) return Guide;
            if (verb == "show")
            {
                var rows = new List<string> { weekData.Show };
                for (var i = 0; i < weekData.Ideas.Length; i++)
                {
                    var id = $"{slateCode}-{i+1}";
                    var current = (await s.Platform.ReadOperatingStateAsync<Episode>(s.Owner.Key(id), ct))?.Payload;
                    var progress = current == null ? "idea" : current.Cuts.Length == 0 ? ReviewStatus(current) :
                        string.Join(", ", current.Cuts.Select(c => $"{c.Channel} {Status(c)}"));
                    rows.Add($"{weekData.Start.AddDays(i):yyyy-MM-dd} · {current?.Code ?? id} · " +
                        $"{current?.Script.YouTubeTitle ?? weekData.Ideas[i].Title}\n{progress}");
                }
                return string.Join("\n\n", rows);
            }
            if (verb == "export") return await Export(s, weekData.Show, Plan(slateCode, weekData), "creator-slate", slateCode, ct);
            return Guide;
        }
        var day = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) - 1;
        var codeKey = $"{slateCode}-{day+1}";
        var keyForEpisode = s.Owner.Key(codeKey);
        var state = await s.Platform.ReadOperatingStateAsync<Episode>(keyForEpisode, ct);
        if(verb=="develop" && words.Length==2 && !match.Groups[3].Success && parts.Length is 2 or 3 && Line(parts[1],150) && (parts.Length==2 || Line(parts[2],600)))
            return await Develop(s,state,parts.Length==3 ? weekData with { Brief=parts[2] } : weekData,codeKey,day,parts[1],ct);
        if (verb == "script" && words.Length == 2 && !match.Groups[3].Success && parts.Length == 3)
        {
            if (state != null) return Describe(state.Payload);
            if (!Https(parts[1], out _) || !Line(parts[2], 800))
                throw new Guidance("Supply a public HTTPS source and up to 800 characters of verified facts. I do not fetch the page.");
            var pitch = weekData.Ideas[day];
            var script = await Compose(s, new { weekData.Show, weekData.Brief, topic=pitch.Title, notes = parts[2] }, ct);
            var next = new Episode(codeKey, 1, weekData.Show, weekData.Start.AddDays(day), pitch,
                parts[1], parts[2], script, msg.Id, msg.Sequence, []);
            return Describe((await Store(s.Platform, keyForEpisode, next, null, "script", ct)).Payload);
        }
        if (state == null) return $"Approve the pitch with Script {codeKey} | source URL | verified notes";
        var e = state.Payload;
        if(e.Studio!=null)
        {
            if (verb=="produce" && words.Length==3 && parts.Length==1)
                return await Commission(s,state,words[1],words[2],ct);
            if (verb=="show" && parts.Length==1)
            {
                await ContinueStudio(s.Context,s.Owner,state,ct);
                return StudioStatus((await s.Platform.ReadOperatingStateAsync<Episode>(keyForEpisode,ct))!.Payload);
            }
            if (verb is not ("approve" or "export" or "posted" or "question") ||
                e.Studio.Complete!=true || e.Studio.Hold!=null) return StudioStatus(e);
        }
        if (verb == "show" && words.Length == 2 && parts.Length == 1)
        {
            if (e.Check is { Clear:null } && msg.Sequence > e.Sequence)
                state = await ReadReview(s, state, ct);
            return Describe((await Advance(s.Context, s.Owner, state, ct)).Payload);
        }
        var replayApproval = verb == "approve" && words.Length == 3 &&
            e.Cuts.Any(x => x.Channel == words[2] && x.Approval == msg.Id);
        var replayReview = verb == "review" && e.Check?.Request == msg.Id;
        if (words[1] != e.Code || msg.Sequence <= e.Sequence && !replayApproval && !replayReview)
            return $"Check the current revision with Show {e.Code}. Earlier decisions cannot change it.";
        if (verb == "review" && words.Length == 2)
            return await RequestReview(s, state, parts, ct);
        if (verb is "render" or "finish" or "brief" or "approve" && e.Check?.Clear != true)
            return ReviewStatus(e);
        if (words.Length == 2)
        {
            if (verb == "brief" && parts.Length == 1) return ArtistBrief(e);
            if (verb == "export" && parts.Length == 1)
                return await Export(s, e.Script.YouTubeTitle, Board(e), "creator-episode", e.Code, ct);
            if (verb == "revise" && parts.Length == 2 && Line(parts[1], 500))
            {
                if (e.Busy || e.Cuts.Any(x => x.OwnerLink != null))
                    return "Wait for current jobs. Create a new episode for a published correction.";
                var updated = await Compose(s, new { e.Show, weekData.Brief, topic=e.Pitch.Title, notes=e.Facts, previous = e.Script, feedback = parts[1] }, ct);
                var revised = e with { Version = e.Version+1, Script = updated, Cuts = [], Educator = null,
                    Master = null, MasterHash = null, Check = null, ScriptMessage = msg.Id, Sequence = msg.Sequence };
                return Describe((await Store(s.Platform, keyForEpisode, revised, state.Revision, "revise", ct)).Payload);
            }
            if (verb is "render" or "finish" && parts.Length == 2 && Line(parts[1], 280))
                return await Produce(s, state, verb == "render", parts[1], ct);
        }
        if (words.Length != 3 || words[2] is not (Kids or Adults)) return Guide;
        var channel = words[2];
        if (verb == "question" && channel == Kids) return "Made for Kids videos have comments disabled. No reply drafted.";
        if (verb == "question" && parts.Length == 2 && Line(parts[1], 400))
        {
            var key = AgentOperatingStateKey.Create("series.reply", new { s.Owner, msg.Id, e.Code });
            var reply = (await s.Platform.ReadOperatingStateAsync<Reply>(key, ct))?.Payload ??
                (await Store(s.Platform, key, await DraftAnswer(s, e, parts[1], ct), null, "reply", ct)).Payload;
            return $"Private reply for review\n{reply.Answer}\n\nFollow-up idea\n{reply.FollowUp}\n\nNothing sent.";
        }
        return await Release(s, state, verb!, channel, parts, ct);
    }

    private static string Status(Cut cut) => cut.OwnerLink != null ? "owner reported, unverified" :
        cut.ChecklistId != null ? "manual package ready" : cut.Approval != null ? "checklist pending" :
        cut.Failure ?? (cut.Delivered ? "ready for review" : "preparing");

    private static string Describe(Episode e)
    {
        var status = e.Cuts.Select(x => $"{x.Channel} · " + (x.OwnerLink != null ? $"owner reported, unverified · {x.OwnerLink}" :
            x.ChecklistId != null ? $"manual package for {x.Account} · {x.ChecklistId}" :
            x.Approval != null ? "checklist pending, repeat Approve with the same details" :
            x.Failure ?? (x.Delivered ? $"review file {x.File!.Sha256[..12]}" : "preparing")));
        var summary = Board(e) + "\n\n" + ReviewStatus(e) + "\n" + string.Join("\n", status);
        if (e.Check?.Clear != true)
            return summary + $"\n\nRevise {e.Code} | feedback · Export {e.Code}";
        return summary +
            $"\n\nRevise {e.Code} | feedback · Export {e.Code} · Brief {e.Code}\n" +
            (e.Cuts.Length == 0 ? $"Render {e.Code} | educator review to authorize a local master, or attach a video with " : "") +
            (e.Cuts.Any(x => x.Channel != Master) ?
                $"Approve {e.Code} youtube | @account | rights and final review note\nUse tiktok for the adult cut." :
                $"Finish {e.Code} | educator review for both caption tracks");
    }

    private static async Task<string> Export(Session s, string title, string body, string type, string code, CancellationToken ct)
    {
        var doc = await s.Platform.Artifacts.CreateAsync(new(title, body, type,
            $"series:{s.Owner.Chat:N}:{type}:{code}", OriginConversationId:s.Owner.Chat,
            StewardOrganizationUserId:s.Owner.Ceo), ct);
        return Link(s, doc.Id);
    }

    private static string Link(Session s, Guid id) =>
        $"[Open in Documents](/organizations/{s.Context.BusinessId}/documents?artifact={id})";
}
