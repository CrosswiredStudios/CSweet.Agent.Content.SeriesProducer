# Series Producer

[Version 0.4.0](releases/0.4.0.md) uses SDK 5.80.0 for shared ticket discussions and recovery within existing permissions.

**Tess Okafor** · [C-Sweet agent release](https://github.com/CrosswiredStudios/CSweet.Agent.Content.SeriesProducer/releases/latest)

Series Producer 0.3.3 keeps the existing agent ID and assembly name so the upgrade can recover the 0.1.0 episode state. Run a seven-day educational show from a private conversation with a human CEO. Choose a lesson, review the source and script, work with an artist, and prepare two distinct 24-second videos. This pilot addresses children aged 7–11 on YouTube and teachers or parents on TikTok. Develop DAY | reviewer name | optional updated brief researches the topic, commissions a tracked review and requests an artist storyboard. Approve the exact Produce command to enable local audio, infographic labels, visual review and both timed caption tracks. Manual Render still makes silent cuts. **The creator publishes in the destination app and handles the public conversation.** No social credentials or background publication are included.

[Version 0.3.3](releases/0.3.3.md) · Tracked reviews supply both exact script-bound verdict headers, the line separator and reason constraints. Production still requires a verified decision from the assigned reviewer.

## Set up the team

- The **Series Producer** is an independently packaged .NET 10 agent. It references the published C-Sweet Agent SDK. Load a reviewed release through the regular agent installation and hiring flow and configure its reasoning provider and model. A local build is only for verification. This preview does not add a catalog listing or change an installed agent.
- An **educator** checks the learning goal, source, demonstration and final cut. The creator records that review. The agent cannot verify the source page or the reviewer's identity.
- **Kai** or another artist can supply the master. Alternatively, enable a local ComfyUI text-to-video operation with prompt, duration and seed controls and budget for four renders. Both paths require a video-edit operation advertising timed captions and caption bottom inset support, plus FFmpeg on the host. Where multiple operations qualify, choose one default. Finishing uses the local media processor and mutes the input.
- Install the **Media Production** and **TikTok Handoff** services in the same business as the producer. Bind `creator.media.captions.v1` and `creator.tiktok.prepare.v1` during installation. Both are offline services. Grant the producer and reviewer their manifest-declared tracked work permissions. The reviewer needs a reasoning provider and model.
- Optionally install `CreatorStudio.csdt` from the CSweet.Plugins.CreatorStudio checkout under **Settings → Plugins → Install → Upload bundle**. Check the publisher, digest, three views and selected business. Removing it leaves the Markdown documents and their revisions intact. The agent also works with plain Documents.

## Run a pilot

Send one command per private message. Replace the example identifiers with the ones in the actual reply. A week has seven day codes. The final number after the dot identifies the script revision.

```text
Week | Pocket Lab | 2027-01-04 | Everyday geometry for ages 7–11 and their teachers. Use simple shapes and invite a prediction.
Show 0123456789ab
Export 0123456789ab
```

Pick a day and provide the evidence for that lesson. The example assumes the first pitch is about rotating squares. Use reviewed notes appropriate to the actual pitch. The agent does not fetch URLs. Keep personal information out of notes, files and viewer questions.

```text
Script 0123456789ab-1 | https://www.mathsisfun.com/geometry/square.html | A square has four equal sides and four right angles. Rotation preserves lengths and angles.
Export 0123456789ab-1.1
Show 0123456789ab-1.1
```

Read the shot list and both sets of captions. Use `Revise 0123456789ab-1.1 | Let viewers predict before showing the corner marks` to request changes. It returns a new code ending in `.2`. Use that code from then on. Revision clears both active cuts and approvals. It waits for pending jobs and is blocked after any reported post. Use a separate episode for a published correction. Exports are snapshots in business Documents. Editing a document does not change the production script, approvals or jobs.

### Check this revision

Use `Review 0123456789ab-1.1 | Ida`, substituting the exact display name of an active Editorial Reviewer. This shares the sourced script and both sets of captions with that employee via a tracked instruction. The reviewer receives no media, credentials or publishing authority. The request is bound to this revision. Repeat the same command to recover a lost assignment response. Use `Show 0123456789ab-1.1` after the result arrives. A decision to revise blocks the artist brief, render, finishing and release. Revise the script and request review again. A successful review still requires a fresh message before production.

For independent human review instead, use `Review 0123456789ab-1.1 | human | reviewer name and findings` before assigning an agent. This is the CEO's attestation. It cannot replace an assigned review on that revision. A pre-upgrade episode with no review record needs this step for new production and approvals. Existing jobs continue to use their retained requests.

### Make one master

1. **With Kai** send `Brief 0123456789ab-1.1`. Review the text and copy it to Kai's direct conversation. Review Kai's storyboard and send the approval Kai specifies. Inspect the resulting master. Attach the cleared 24-second MP4 or WebM to the **Finish** message in the producer conversation. This gives the producer access to just that copy. Another artist's cleared file works too.
2. **With the producer** send `Render 0123456789ab-1.1 | Educator checked the four shots and rotation explanation`. This authorizes a local master. Watch the returned video before sending **Finish** without an attachment.

### Review, release and learn

```text
Finish 0123456789ab-1.1 | Educator confirmed that the corners and side marks stay attached as the square turns
Approve 0123456789ab-1.1 youtube | @Lab | Checked file, captions, rights, audience and disclosures
Approve 0123456789ab-1.1 tiktok | @Lab | Checked file, rights, disclosures and teacher prompts
```

1. Wait for each private preview before approving it. Verify the entire 1080 × 1920 video, especially the final caption and any generated depiction of a physical or mathematical result. Each approval creates one account-specific checklist tied to a file's SHA-256 and revision. Approval here prepares the handoff only.
2. Use the checklist, matching file and copy in the destination app. Confirm the channel, audience, disclosures, interaction settings and visibility. For this child-directed YouTube series, choose Made for Kids. Confirm publication separately in each app. Record the actual canonical post URLs with `Posted 0123456789ab-1.1 youtube | https://www.youtube.com/shorts/VIDEO_ID` and `Posted 0123456789ab-1.1 tiktok | https://www.tiktok.com/@Lab/video/VIDEO_ID`. The producer records owner reports as **unverified** and strips URL query parameters.
3. Use `Show 0123456789ab` to check daily coverage. This is a calendar of work, with no recurring dispatch or automatic upload.
4. Moderate in the platform. For a de-identified adult question, try `Question 0123456789ab-1.1 tiktok | What if the shape were a rectangle?`. Review the private draft and consider the follow-up idea for the next week. YouTube reply drafts are disabled for this series. See the channel references in the C-Sweet repository under `docs/implementation/features/creator-studio.md`.

## Recovery and ownership

[SeriesProducer.cs](src/CSweet.Agent.SeriesProducer/SeriesProducer.cs) checks the current organization, two participants, active CEO, original message and episode revision. [Editorial.cs](src/CSweet.Agent.SeriesProducer/Editorial.cs) asks for editorial judgment with one correction. Code supplies dates, identities, timings and authority. [Production.cs](src/CSweet.Agent.SeriesProducer/Production.cs) registers pending work before submission. A completion event, attention review or `Show` with an episode code reads current state, checks the job identity and delivers results by stable message key. At most 24 episodes can be tracked concurrently. After one unconfirmed retry, inspect the service queue before revising. Never repeat a possibly accepted external upload based on a missing notification.

[Release.cs](src/CSweet.Agent.SeriesProducer/Release.cs) checks the current job and asset before creating a release document. For a pending checklist, repeat the same approval details. If the account or file changed, stop and review. Neither the document plug-in nor the producer holds publishing credentials. A future publishing plug-in would need separate account authorization, a destination preview, confirmation of the exact action and a verified receipt. The shared media change adds an optional pixel inset to timed captions. Older recipes keep their placement.

## Verification

Run `dotnet test -c Release --filter Category=AgentHarness` here to exercise the producer's public callback and revision handling. Run `dotnet run --project src/CSweet.Agent.SeriesProducer -c Release -- --self-test` to verify the manifest and agent identity. Use `dotnet pack src/CSweet.Agent.SeriesProducer -c Release` for the NuGet package.

The full workflow is in C-Sweet's `tests/CSweet.CreatorWorkflow.Tests`. Run `./scripts/Test-CreatorWorkflow.ps1 -RepositoriesRoot D:\Repositories` from that checkout, replacing the example parent directory if needed. This tests tracked review and redelivery over retained state, the Kai 0.9 storyboard handoff, real FFmpeg processing of deterministic footage, caption placement, separate sign-offs and owner-reported URLs. The run records no public activity.
