using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SeriesProducer.Tests;

[Trait("Category","AgentHarness")]
public sealed class ReviewTests
{
    // Exact failed second reply from the live Pocket Lab pitch run.
    private const string OverlongSlate="""{"ideas":[{"title":"Why do sycamore seeds spin?","lesson":"Cause: the uneven wing traps a swirl adding drag, so the seed spins and falls slower. Hook: one seed dropped past a bark branch onto dark felt."},{"title":"How do water striders float?","lesson":"Cause: water molecules cling together, so the surface acts like a stretched skin that dents but holds. Hook: macro of a strider's rippling dimple."},{"title":"Why do pinecones shut when damp?","lesson":"Cause: inner cone-wall cells swell more than outer ones when wet, bending each scale inward. Hook: a cone opening on a dry shelf, then closing in mist."},{"title":"Why does an icicle grow at the tip?","lesson":"Cause: each drop freezes onto the surface layer by layer in air just below freezing, so length builds from the tip. Hook: time-lapse of rings stacking."},{"title":"How does a tendril find a stick?","lesson":"Cause: touching one side makes that side grow slower, so the tendril curls toward the support. Hook: a loose coil drifting through a twig hedge, snagging."},{"title":"Why does colour spread in still water?","lesson":"Cause: jostling water molecules carry dye from crowded places into empty ones, faster when warm. Hook: one ink drop blooming in a glass tank, warm beside cold."},{"title":"Why do sand ripples walk forward?","lesson":"Cause: wind rolls grains up a slope until they topple over the crest, so the ripple shape moves on. Hook: wide shot of grains leaping across a dune field."}]}""";

    [Fact]
    public async Task Unreviewed_or_changed_script_never_exposes_artist_brief()
    {
        var runtime=new AgentTestRuntime();
        _=new OperatingStateFixture(runtime);
        Guid org=Guid.NewGuid(),human=Guid.NewGuid(),agent=Guid.NewGuid(),role=Guid.NewGuid(),room=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var chat=new CommunicationChat(room,"Review",null,true,true,false,false,now,
            [new(agent,"Producer","Agent","Member"),new(human,"Creator","Human","Member")],null,null,0);
        var history=new List<CommunicationMessage>();
        runtime.RegisterCapability<JsonElement,object>(CommunicationCapabilities.ChatRead,(q,token) =>
            Task.FromResult<object>(q.TryGetProperty("chatId",out _)
                ? new CommunicationMessages(history) : new CommunicationHub(agent,agent,false,true,[chat])));
        runtime.RegisterCapability<JsonElement,OrganizationSnapshotResponse>(PlatformCapabilities.OrganizationSnapshotRead,(_,_) =>
            Task.FromResult(new OrganizationSnapshotResponse(org,"Active",
                [new(human,"Creator","Human",role,null,null,true)],[new(role,"CEO","","[]")],[],[],[],now)));
        var inferences=0;
        runtime.RegisterCapability<JsonElement,JsonElement>(PlatformCapabilities.LlmChatStream,(q,_)=>
        {
            if (++inferences==1)
                return Task.FromResult(JsonSerializer.SerializeToElement(new {text=OverlongSlate,role="assistant"}));
            if (inferences==2)
            {
                Assert.Contains("idea 3 lesson",q.GetRawText());
                Assert.Contains("idea 7 lesson",q.GetRawText());
                Assert.DoesNotContain("idea 1 lesson",q.GetRawText());
            }
            if (inferences>2)
            {
                var prompt=q.GetProperty("messages")[1].GetProperty("text").GetString()!;
                Assert.DoesNotContain("A square has five sides.",prompt);
                Assert.Contains("Shape 1?",prompt);
                Assert.Contains("Squares have four sides.",prompt);
                Assert.Contains("Geometry",prompt);
            }
            if(inferences==3)
                return Task.FromResult(JsonSerializer.SerializeToElement(new {text="""{"youTubeTitle":"Why Raisins Dance Up and Down in Fizzy Water","tikTokCopy":"Ages 7 to 11: this raisin art is a schematic model, not a photo. Six raisins sink, denser than the fizzy liquid. Bubbles cling to wrinkles, adding size with almost no extra mass, so they rise. Bubbles pop, they sink, and the dance stops as gas runs out.","shots":[{"label":"Sinking Start","visual":"Clean flat infographic of a tall clear glass of fizzy water on a plain pale background, six dark wrinkled raisins sinking to the bottom, tiny bubbles rising past them, one consistent style, no text or arrows.","kids":"Raisins sink, denser than water.","adults":"Six raisins settle at bottom."},{"label":"Bubble Coating","visual":"Same glass, camera zooms to one raisin as a schematic model, not a photo: small carbon dioxide bubbles clinging to its wrinkled surface, wrinkled skin highlighted, flat clean style, no text or arrows.","kids":"Bubbles stick to the wrinkles.","adults":"Model zoom: bubbles on wrinkles."},{"label":"Density Drop","visual":"Same glass, side-by-side schematic model: one raisin below the water line sinking, one with a bubble coat rising, bubble coat adding size with almost no extra mass, flat clean style, no text or arrows.","kids":"Bubbles add size, almost no weight.","adults":"Coated raisin rises, plain sinks."},{"label":"Cycle Ends","visual":"Same glass, a bubble-coated raisin at the surface with its bubbles bursting, then that same raisin sinking back down, fizzy water now flat with fewer bubbles, consistent flat style, no text.","kids":"Gas runs out, dancing stops.","adults":"Bubbles pop, raisin sinks."}]}""",role="assistant"}));
            if(inferences==4) Assert.Contains("Replace tikTokCopy",q.GetRawText());
            var text=inferences==2
                ? JsonSerializer.Serialize(new {ideas=Enumerable.Range(1,7).Select(i=>new { title=$"Shape {i}?",lesson="A square has five sides." })})
                : JsonSerializer.Serialize(new {youTubeTitle="Shapes",tikTokCopy="Ask the class.",
                    shots=Enumerable.Range(1,4).Select(i=>new {visual=$"Show shape {i}.",kids="Count sides.",adults="Ask for a guess."})});
            return Task.FromResult(JsonSerializer.SerializeToElement(new {text,role="assistant"}));
        });
        var installation=Guid.NewGuid();
        async Task<string> Ask(string text,Guid? original=null)
        {
            var host=new AgentTestHost(new SeriesProducer(),runtime,
                new(agent.ToString(),"Producer",null,"Manager",null,[],null,null,null),org.ToString(),installation.ToString());
            await host.ApplyConfigurationAsync(new(installation,"1.0",new Dictionary<string,JsonElement>
                { ["llmProviderId"]=JsonSerializer.SerializeToElement(role),["llmModel"]=JsonSerializer.SerializeToElement("scripted") },[],1,"test"));
            var id=original ?? Guid.NewGuid();
            if(history.All(x=>x.Id!=id)) history.Add(new(id,history.Count+1,room,human,"Creator","Human",text,now));
            var turn=new CommunicationMessageReceivedEvent(role,room.ToString(),human.ToString(),text,
                new Dictionary<string,string>{{CommunicationMessageContextKeys.SenderOrganizationUserId,human.ToString()}},id,1,id);
            var answer=await host.DeliverEventAsync(CommunicationEvents.MessageReceived,turn,id);
            Assert.True(answer.Succeeded,answer.Error);
            return runtime.Progress.Last().GetProperty("delta").GetString()!;
        }
        var first=Guid.NewGuid();
        var day=first.ToString("N")[..12]+"-1";
        await Ask("Week | Show | 2027-03-01 | Geometry",first);
        await Ask($"Script {day} | https://example.org/shapes | Squares have four sides.");
        Assert.Contains("reviewer employee",await Ask($"Brief {day}.1"));
        var choice=Guid.NewGuid();
        var command=$"Review {day}.1 | human | Checked by educator";
        await Ask(command,choice);
        Assert.Contains("Storyboard",await Ask($"Brief {day}.1"));
        await Ask($"Revise {day}.1 | Different order");
        Assert.Contains("Earlier decisions",await Ask(command,choice));
        Assert.Contains("reviewer employee",await Ask($"Brief {day}.2"));
        Assert.Equal(5,inferences);
    }
}
