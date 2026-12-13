using System.Text.RegularExpressions;
using CSweet.Agent.SDK;

namespace CSweet.Agent.SeriesProducer;

public sealed partial class SeriesProducer
{
    private sealed record PreparedPost(string Mode,string Account,string Copy,string Sha256,string Instructions);

    private static async Task<string> Release(Session s, AgentOperatingState<Episode> state, string verb, string channel,
        string[] parts, CancellationToken ct)
    {
        var e = state.Payload;
        var cut = e.Cuts.SingleOrDefault(x => x.Channel == channel);
        if (cut is not { Delivered:true, File:not null }) return "Review a finished cut for this channel first.";
        var p = s.Platform;
        var key = s.Owner.Key(e.Key);
        if (verb == "posted" && parts.Length == 2)
        {
            if (!cut.ChecklistId.HasValue) return "Approve the exact cut and account before recording a post.";
            if (cut.OwnerLink != null) return $"Already reported by the owner, unverified · {cut.OwnerLink}";
            if (!Https(parts[1], out var url) || url == null ||
                !(channel == Kids
                    ? url.Host is "youtube.com" or "www.youtube.com" &&
                        Regex.IsMatch(url.AbsolutePath, @"^/shorts/[a-zA-Z0-9_-]{11}/?\z")
                    : url.Host is "tiktok.com" or "www.tiktok.com" &&
                        Regex.IsMatch(url.AbsolutePath, "^/" + Regex.Escape(cut.Account!) + @"/video/[0-9]{8,24}/?\z")))
                return "Use the full YouTube Shorts link or the TikTok video link for the approved account.";
            var receipt = cut with { OwnerLink = url.GetLeftPart(UriPartial.Path), Receipt = s.Message.Id };
            await Store(p, key, e.Replace(receipt) with { Sequence = s.Message.Sequence }, state.Revision,
                $"reported.{s.Message.Id:N}", ct);
            return $"Owner reported, unverified · {receipt.OwnerLink}";
        }
        if (verb != "approve" || parts.Length != 3 || !Regex.IsMatch(parts[1], @"^@[a-zA-Z0-9_.-]{2,60}\z") ||
            !Line(parts[2], 280)) return Guide;
        if (cut.PreviewSequence <= 0 || s.Message.Sequence <= cut.PreviewSequence)
            return "This message predates the preview. Review the actual video and send a fresh approval.";
        if (cut.Approval != null && (parts[1] != cut.Account || parts[2] != cut.Review))
            return "The existing decision is bound to different details. Revise before changing a release.";
        if (cut.ChecklistId is { } existing) return Link(s, existing);
        var job = await Find(p, Request(s.Owner, e, cut), cut.Job, ct);
        if (job is not { Status:"Succeeded", Assets.Count:1 } || job.Assets[0] != cut.File ||
            job.OperationConfigurationId != cut.Operation) return "The approved media is unavailable or changed. Hold this release.";
        if (cut.Approval == null)
        {
            string? handoff = null;
            if (channel == Adults)
            {
                var prepared=await p.InvokeAsync<object,PreparedPost>("creator.tiktok.prepare.v1",
                    new { account=parts[1], copy=e.Script.TikTokCopy, sha256=cut.File.Sha256, audience="adults" },ct);
                if (prepared.Mode!="manual" || prepared.Account!=parts[1] || prepared.Copy!=e.Script.TikTokCopy ||
                    prepared.Sha256!=cut.File.Sha256 || !Line(prepared.Instructions,600))
                    return "The TikTok handoff does not match this review. Hold the release.";
                handoff=prepared.Instructions;
            }
            cut = cut with { Approval = s.Message.Id, Account = parts[1], Review = parts[2], Handoff=handoff };
            e = e.Replace(cut) with { Sequence = s.Message.Sequence };
            state = await Store(p, key, e, state.Revision, $"approve.{s.Message.Id:N}", ct);
        }
        var document = await p.Artifacts.CreateAsync(new($"{e.Show} · {channel} · {e.Code}", Checklist(e, cut),
            "creator-release", $"series:release:{cut.Approval:N}", OriginConversationId:s.Owner.Chat,
            StewardOrganizationUserId:s.Owner.Ceo), ct);
        if (document.Id == Guid.Empty) return "Cannot confirm the release checklist. Check Documents.";
        await Store(p, key, e.Replace(cut with { ChecklistId = document.Id }), state.Revision,
            $"checklist.{cut.Approval:N}", ct);
        return $"{Link(s, document.Id)} · {channel} · {cut.Account} · {cut.File.Sha256[..12]}\n" +
            $"Nothing posted. Complete publication in the destination app, then send Posted {e.Code} {channel} | URL.";
    }
}
