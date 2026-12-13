using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SeriesProducer;

internal sealed record CaptionCue(int Start, int End, string Text) { public bool Callout {get;init;} }

public sealed partial class SeriesProducer
{
    private const string WatchKey = "series.pending.v1";
    private sealed record Watch(Owner Owner, string Key);
    private sealed record Queue(Watch[] Items);

    private static async Task WatchEpisode(PlatformCapabilityClient p, Watch watch, bool add, CancellationToken ct)
    {
        var queue = await p.ReadOperatingStateAsync<Queue>(WatchKey, ct);
        var entries = queue?.Payload.Items ?? [];
        if (entries.Contains(watch) == add) return;
        if (add && entries.Length >= 24)
            throw new Guidance("There are 24 active episodes. Resolve pending jobs before starting more.");
        Queue next = new(add ? [.. entries, watch] : entries.Where(x => x != watch).ToArray());
        await Store(p, WatchKey, next, queue?.Revision,
            AgentOperatingStateKey.Create("series.watch", new { watch, add }), ct);
    }

    public override Task HandleAttentionReviewAsync(AgentAttentionReviewContext review,
        AgentRuntimeContext context, CancellationToken token) => Reconcile(context, null, token);

    private async Task Reconcile(AgentRuntimeContext ctx, Guid? jobId, CancellationToken ct, Guid? delegationId=null)
    {
        var p = ctx.Platform;
        var queue = await p.ReadOperatingStateAsync<Queue>(WatchKey, ct);
        foreach (var watch in queue?.Payload.Items ?? [])
        {
            try
            {
                var state = await p.ReadOperatingStateAsync<Episode>(watch.Owner.Key(watch.Key), ct);
                if(delegationId!=null && (state?.Payload.Studio==null || state.Payload.Check?.Delegation!=delegationId)) continue;
                if(state?.Payload.Studio!=null)
                {
                    if ((!jobId.HasValue || state.Payload.Cuts.Any(x=>x.Job==jobId || x.Job==null)) &&
                        await Authorized(watch.Owner,ctx,ct))
                        await ContinueStudio(ctx,watch.Owner,state,ct);
                    continue;
                }
                if (state == null || !state.Payload.Busy)
                {
                    await WatchEpisode(p, watch, false, ct);
                    continue;
                }
                if (jobId.HasValue && state.Payload.Cuts.All(x => x.Job.HasValue && x.Job != jobId)) continue;
                if (await Authorized(watch.Owner, ctx, ct))
                    await Advance(ctx, watch.Owner, state, ct);
            }
            catch (AgentModelJsonException error)
            {
                var current=await p.ReadOperatingStateAsync<Episode>(watch.Owner.Key(watch.Key),ct);
                if(current?.Payload.Studio==null) throw;
                var episode=current.Payload;
                var ownerMessage=episode.Studio.Accepted ?? episode.Studio.Choice;
                var history=await p.Communication.ReadChatAsync(watch.Owner.Chat,ct);
                var source=history.Messages.SingleOrDefault(m=>m.Id==ownerMessage && m.SenderOrganizationUserId==watch.Owner.Ceo);
                if(source!=null) await HoldStudio(new(watch.Owner,ctx,null,source),current,
                    "Model response failed validation after correction. "+error.Problem,ct);
            }
            catch (Guidance error)
            {
                await p.Communication.SendMessageAsync(watch.Owner.Chat,error.Message,Array.Empty<Guid>(),
                    $"series-guidance:{watch.Key}:{Hash(error.Message)}",ct);
            }
            catch (PlatformCapabilityException)
            {
                // The retained request is recoverable from Show or the next attention review.
                // A temporarily unavailable episode must not starve other conversations.
            }
        }
    }

    private static bool Supports(MediaProviderSummary provider, MediaProviderOperation operation, bool generate)
    {
        var catalog = provider.ConfigurationSchemas;
        if (!provider.Eligible || catalog.ValueKind != JsonValueKind.Object ||
            !catalog.TryGetProperty("media.production.v1", out var features) || features.ValueKind != JsonValueKind.Object)
            return false;
        if (!generate) return features.TryGetProperty("timedCaptions", out var captions) && captions.ValueKind == JsonValueKind.True &&
            features.TryGetProperty("captionBottomInset", out var margin) && margin.ValueKind == JsonValueKind.True;
        return features.TryGetProperty("localProvider", out var local) && local.ValueKind == JsonValueKind.True &&
            features.TryGetProperty("sequenceOperations", out var ids) && ids.ValueKind == JsonValueKind.Array &&
            ids.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.TryGetGuid(out var id) && id == operation.Id);
    }

    private sealed record Track(CaptionCue[] Cues);
    private static async Task<CaptionCue[]> PlanCaptions(PlatformCapabilityClient platform,
        string[] captions,CancellationToken token)
    {
        var track=await platform.InvokeAsync<object,Track>("creator.media.captions.v1",
            new { captions, secondsPerShot=6 },token);
        static string Flatten(string text) => string.Join(" ",text.Split([' ','\n'],StringSplitOptions.RemoveEmptyEntries));
        if (track.Cues==null || track.Cues.Length!=captions.Length || track.Cues.Where((cue,i)=>
            cue==null || cue.Start!=i*6 || cue.End!=(i+1)*6 || string.IsNullOrWhiteSpace(cue.Text) ||
            cue.Text.Split('\n') is not { Length:1 or 2 } lines || lines.Any(line=>!Line(line,24)) ||
            Flatten(cue.Text)!=Flatten(captions[i])).Any())
            throw new Guidance("Caption service changed the script or timing. No edits submitted.");
        return track.Cues;
    }

    private static async Task<string> Produce(Session s, AgentOperatingState<Episode> state, bool generate,
        string review, CancellationToken ct)
    {
        var e = state.Payload;
        var p = s.Platform;
        var attachments = s.Message.Attachments;
        if (e.Busy || e.Cuts.Any(x => x.Channel != Master) || generate && e.Cuts.Length != 0)
            return Describe((await Advance(s.Context, s.Owner, state, ct)).Payload);
        if (generate && attachments.Count != 0) return "Use Finish to caption a cleared video attachment.";
        if (!generate)
        {
            if (attachments.Count == 1 && attachments[0] is { ContentType:"video/mp4" or "video/webm", MediaAssetId:Guid id } file &&
                file.MessageId == s.Message.Id && id != Guid.Empty && file.SizeBytes > 0 && Digest(file.Sha256))
                e = e with { Master = id, MasterHash = file.Sha256 };
            else if (attachments.Count != 0 || e.Master == null)
                return "Attach one cleared 24-second MP4 or WebM, or review the generated master first.";
            else if (e.Cuts.Single(x => x.Channel == Master).PreviewSequence >= s.Message.Sequence)
                return "Review the master and send a fresh Finish command after the preview.";
        }
        var type = generate ? MediaOperationTypeKeys.VideoGenerateV1 : MediaOperationTypeKeys.VideoEditV1;
        var providers = await p.ReadMediaProvidersAsync(new([type]), ct);
        var eligible = (from provider in providers
                        from op in provider.Operations
                        where op.OperationTypeKey == type && Supports(provider, op, generate)
                        select (provider.InstallationId, Op:op)).ToArray();
        var selected = eligible.Length == 1 ? eligible : eligible.Where(x => x.Op.IsDefault).ToArray();
        if (selected.Length != 1)
            return generate ? "Choose a default local text-to-video workflow with seed and duration controls, or attach a cleared video with Finish."
                : "Enable a default video editing operation on a host with timed captions and bottom inset support. Finishing runs locally.";
        Cut PlanCut(string role) => new(role, s.Message.Id, selected[0].InstallationId, selected[0].Op.Id);
        // Freeze both tracks before submitting either job. Delivery recovery must not re-plan approved text.
        Cut[] cuts;
        if (generate) cuts=[PlanCut(Master)];
        else
        {
            var kids=await PlanCaptions(p,e.Script.Shots.Select(x=>x.Kids).ToArray(),ct);
            var adults=await PlanCaptions(p,e.Script.Shots.Select(x=>x.Adults).ToArray(),ct);
            cuts=[..e.Cuts,PlanCut(Kids) with { Cues=kids },PlanCut(Adults) with { Cues=adults }];
        }
        var pending = e with
        {
            Sequence = s.Message.Sequence, Educator = review,
            Cuts = cuts
        };
        // Register before any effect. A crash before the CAS leaves at most an empty watch.
        await WatchEpisode(p, new(s.Owner, e.Key), true, ct);
        var saved = await Store(p, s.Owner.Key(e.Key), pending, state.Revision, $"prepare.{s.Message.Id:N}", ct);
        return Describe((await Advance(s.Context, s.Owner, saved, ct)).Payload);
    }

    private static RequestMediaJobRequest Request(Owner owner, Episode e, Cut cut)
    {
        var generate = cut.Channel == Master;
        var shots = e.Script.Shots;
        var studio=e.Studio;
        var production = new
        {
            exports = new[] { new { width = 1080, height = 1920, seconds = 24, format = "mp4", fps = 30,
                fontSize = 58, captionBottomInset = generate ? (int?)null : 340, mute = studio==null } },
            local = !generate, localOnly = true, shotSeconds = 6,
            generateAudio=generate && studio!=null,
            continuousShots=generate && studio!=null,
            shots = generate ? studio?.Board?.Select(x=>x+(studio.Repair==null ? "" : " Correction: "+studio.Repair)).ToArray() ??
                shots.Select(s => "Original vertical illustration, no lettering. " + s.Visual).ToArray() : null,
            // A pre-upgrade pending edit has no persisted track. Reconstruct its original recipe only.
            captions = generate ? studio==null ? null : shots.Select((shot,i)=>new CaptionCue(6*i,6*i+6,shot.Label!)
                { Callout=true }).ToArray() : cut.Cues ?? shots.Select((shot,i)=>
                new CaptionCue(6*i,6*i+6,Wrap(cut.Channel==Kids ? shot.Kids : shot.Adults))).ToArray()
        };
        var input = JsonSerializer.SerializeToElement(new
        {
            prompt = generate ? studio?.Board?[0] ?? shots[0].Visual : "Apply reviewed, timed captions to the supplied master.",
            production, aspectRatio = "9:16", durationSeconds = 24,
            width = generate ? 576 : (int?)null, height = generate ? 1024 : (int?)null,
            sourceAssetIds = generate ? null : new[] { e.Master!.Value }
        },JsonSerializerOptions.Web);
        return new(Guid.Empty, null, cut.Provider,
            generate ? MediaOperationTypeKeys.VideoGenerateV1 : MediaOperationTypeKeys.VideoEditV1,
            input, JsonSerializer.SerializeToElement(new { operationConfigurationId = cut.Operation }),
            $"series:{cut.Request:N}:{cut.Channel}"+(studio==null ? "" : $":{studio.Recovery}")) { Origin = new(owner.Chat, cut.Request) };
    }

    private static bool Digest(string? hash) => hash is { Length:64 } && hash.All(Uri.IsHexDigit);
    private static bool Valid(MediaJobAsset asset) => asset is
        { ContentType:"video/mp4", Width:1080, Height:1920, Size:>0, DurationSeconds:>=23.95 and <=24.05 }
        && asset.Id != Guid.Empty && Digest(asset.Sha256);

    private static async Task<MediaJob?> Find(PlatformCapabilityClient p, RequestMediaJobRequest request,
        Guid? id, CancellationToken ct)
    {
        var data = await p.ReadMediaJobsAsync(new(id) { IdempotencyKey = request.IdempotencyKey }, ct);
        var jobs = data.Deserialize<MediaJob[]>(JsonSerializerOptions.Web) ?? [];
        return jobs.SingleOrDefault(j => (!id.HasValue || j.Id == id) && j.Origin == request.Origin &&
            j.OperationTypeKey == request.OperationTypeKey && j.ProviderInstallationId == request.ProviderInstallationId);
    }

    private static async Task<AgentOperatingState<Episode>> Advance(AgentRuntimeContext ctx, Owner owner,
        AgentOperatingState<Episode> state, CancellationToken ct)
    {
        var p = ctx.Platform;
        var key = owner.Key(state.Payload.Key);
        foreach (var entry in state.Payload.Cuts.Where(x => !x.Delivered))
        {
            var planned = entry;
            var e = state.Payload;
            var request = Request(owner, e, planned);
            var job = await Find(p, request, planned.Job, ct);
            async Task Hold(string reason)
            {
                var held = planned with { Delivered = true,
                    Failure = $"On hold. {reason} Check media jobs before revising." };
                await p.Communication.SendMessageAsync(owner.Chat, $"{e.Code} · {held.Channel} · {held.Failure}", Array.Empty<Guid>(),
                    $"series-hold:{held.Request:N}:{held.Channel}", ct);
                state = await Store(p, key, e.Replace(held), state.Revision, $"hold.{held.Request:N}.{held.Channel}", ct);
            }
            if (job == null && planned.Job == null)
            {
                // Retry by exact identity, including after a lost response. Recheck the originating
                // command while a job is unconfirmed, never infer a request from a wake.
                var history = (await p.Communication.ReadChatAsync(owner.Chat, ct)).Messages;
                var source = history.SingleOrDefault(x => x.Id == planned.Request && x.ChatId == owner.Chat &&
                    x.SenderOrganizationUserId == owner.Ceo && x.SenderEmployeeType == "Human");
                var parts = source?.Content.Trim().Split('|', StringSplitOptions.TrimEntries);
                var action = planned.Channel == Master ? "render" : "finish";
                if (source == null || parts is not [var command, var note] ||
                    !command.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual([action, e.Code]) ||
                    note != e.Educator || planned.Channel != Master && !history.Any(m => m.ChatId == owner.Chat &&
                        m.Sequence <= source.Sequence && m.Attachments.Any(a => a.MessageId == m.Id &&
                            a.MediaAssetId == e.Master && a.Sha256 == e.MasterHash)))
                {
                    await Hold("Could not verify the original review or source file.");
                    continue;
                }
                if (planned.Attempts >= 2)
                {
                    await Hold("Could not confirm the request after one retry.");
                    continue;
                }
                planned = planned with { Attempts = planned.Attempts + 1 };
                e = e.Replace(planned);
                state = await Store(p, key, e, state.Revision,
                    $"attempt.{planned.Request:N}.{planned.Channel}.{planned.Attempts}", ct);
                job = (await p.RequestMediaJobAsync(request, ct)).Deserialize<MediaJob>(JsonSerializerOptions.Web);
            }
            if (job == null || job.Id == Guid.Empty || job.Origin != request.Origin ||
                job.ProviderInstallationId != planned.Provider || job.OperationConfigurationId != planned.Operation ||
                job.OperationTypeKey != request.OperationTypeKey)
            {
                await Hold("The media job is missing or does not match.");
                continue;
            }
            var cut = planned with { Job = job.Id };
            if (job.Status is "Succeeded" or "Canceled" or "Failed")
            {
                var file = job.Status == "Succeeded" && job.Assets.Count == 1 && Valid(job.Assets[0]) ? job.Assets[0] : null;
                var failure = file != null ? null : job.ErrorCode ?? "invalid or incomplete video";
                var text = file != null ? $"AI-generated media · {e.Code} · {cut.Channel} · 24 s · {file.Sha256[..12]}\n" +
                    (cut.Channel == Master ? $"Check the master. Finish {e.Code} | educator review creates two captioned cuts." :
                        $"Review the complete cut and rights before Approve {e.Code} {cut.Channel} | @account | final review.")
                    : $"{e.Code} · {cut.Channel} failed ({failure}). Check the source or workflow before revising.";
                var notice = await p.Communication.SendMessageAsync(owner.Chat, text, file == null ? [] : [file.Id],
                    $"media-result:{job.Id:D}", ct);
                if (notice.ChatId != owner.Chat || notice.SenderOrganizationUserId != owner.Self ||
                    file != null && !notice.Attachments.Any(a => a.MediaAssetId == file.Id && a.Sha256 == file.Sha256))
                    continue;
                cut = cut with { Delivered = true, File = file, Failure = failure, PreviewSequence = notice.Sequence };
                if (cut.Channel == Master && file != null) e = e with { Master = file.Id, MasterHash = file.Sha256 };
            }
            if (cut != planned)
                state = await Store(p, key, e.Replace(cut), state.Revision, $"job.{job.Id:N}.{cut.Delivered}", ct);
        }
        if (!state.Payload.Busy) await WatchEpisode(p, new(owner, state.Payload.Key), false, ct);
        return state;
    }
}
