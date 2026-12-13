using CSweet.Agent.SDK;
using CSweet.Agent.SeriesProducer;
using Microsoft.Extensions.Hosting;

if (args.Contains("--self-test", StringComparer.Ordinal))
{
    var manifest = await AgentManifestLoader.LoadAsync(Path.Combine(AppContext.BaseDirectory, "csweet-plugin.json"), default);
    var agent = new SeriesProducer();
    var result = await new AgentTestRuntime().ExecuteCapabilityAsync(agent, "assistant.converse.v1", new { });
    if (!result.Succeeded || manifest.Id != agent.AgentId || agent.Version != manifest.Version)
        throw new InvalidOperationException("Check the producer manifest and runtime.");
    Console.WriteLine($"{manifest.Id} {manifest.Version} OK");
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.AddCSweetAgent<SeriesProducer>();
await builder.Build().RunAsync();
