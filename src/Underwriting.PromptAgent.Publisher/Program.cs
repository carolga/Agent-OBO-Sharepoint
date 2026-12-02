using System.Text.Json;
using Azure.Identity;
using Underwriting.PromptAgent.Publisher;

var manifestPath = Path.Combine(AppContext.BaseDirectory, "agent.json");
var manifest = JsonSerializer.Deserialize<PromptAgentManifest>(
    await File.ReadAllTextAsync(manifestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))
    ?? throw new InvalidOperationException("The Prompt Agent manifest is empty.");
var settings = PromptAgentPublishSettings.FromEnvironment(manifest);

using var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var credential = new DefaultAzureCredential();
var publisher = new PromptAgentPublisher(httpClient, credential);

if (args.Length == 0)
{
    var result = await publisher.PublishAsync(settings, CancellationToken.None);
    Console.WriteLine($"Published {result.Name} version {result.Version}.");
}
else if (args is ["--compare", var version])
{
    var comparison = await publisher.CompareAsync(settings, version, CancellationToken.None);
    if (comparison.Matches)
    {
        Console.WriteLine($"Foundry {comparison.Name} version {comparison.Version} matches the local definition.");
    }
    else
    {
        Console.WriteLine(
            $"Foundry {comparison.Name} version {comparison.Version} differs from local fields: " +
            $"{string.Join(", ", comparison.Differences)}.");
        return 2;
    }
}
else
{
    throw new ArgumentException(
        "Usage: PromptAgent.Publisher [--compare <version>]. Without arguments, a new agent version is published.");
}

return 0;
