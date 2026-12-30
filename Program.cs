using Telegram.Bot;
using WeaveNode.Services;

ConfigureProxyEnvironment();

var arguments = args ?? Array.Empty<string>();
var publishAllTested =
    arguments.Contains("--publish-all-tested", StringComparer.OrdinalIgnoreCase) ||
    string.Equals(
        Environment.GetEnvironmentVariable("PUBLISH_ALL_TESTED_CONFIGS"),
        "true",
        StringComparison.OrdinalIgnoreCase);

if (arguments.Contains("--serve-api", StringComparer.OrdinalIgnoreCase))
{
    await WeaveNode.ProbeReportApi.RunAsync();
    return 0;
}

if (arguments.Contains("--test-telegram", StringComparer.OrdinalIgnoreCase) ||
    arguments.Contains("--telegram-check", StringComparer.OrdinalIgnoreCase))
{
    await RunTelegramSmokeTestAsync();
    return Environment.ExitCode;
}

var pipelineMode = arguments.FirstOrDefault(argument =>
    argument.Equals("collect", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("validate", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("aggregate", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("publish", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("restore-outputs", StringComparison.OrdinalIgnoreCase) ||
    argument.Equals("maintenance", StringComparison.OrdinalIgnoreCase));

var options = new UpdaterOptions();
var commands = new ConfigurationPipelineCommands();
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
using var runBudget = new CancellationTokenSource(
    TimeSpan.FromMinutes(options.RunBudgetMinutes));
using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(
    cancellation.Token,
    runBudget.Token);

try
{
    if (pipelineMode is not null)
    {
        if (pipelineMode.Equals("collect", StringComparison.OrdinalIgnoreCase))
            return await commands.CollectAsync(runCancellation.Token);

        if (pipelineMode.Equals("validate", StringComparison.OrdinalIgnoreCase))
        {
            var workerIndex = Array.FindIndex(arguments,
                argument => argument.Equals("--worker-id", StringComparison.OrdinalIgnoreCase));
            var workerId = workerIndex >= 0 && workerIndex + 1 < arguments.Length
                ? arguments[workerIndex + 1]
                : Environment.GetEnvironmentVariable("VPN_WORKER_ID");
            return await commands.ValidateAsync(workerId ?? "", runCancellation.Token);
        }

        if (pipelineMode.Equals("aggregate", StringComparison.OrdinalIgnoreCase))
            return await commands.AggregateAsync(runCancellation.Token);

        if (pipelineMode.Equals("publish", StringComparison.OrdinalIgnoreCase))
            return await commands.PublishAsync(publishAllTested, runCancellation.Token);

        if (pipelineMode.Equals("restore-outputs", StringComparison.OrdinalIgnoreCase))
            return await commands.RestoreOutputsAsync(runCancellation.Token);

        return await commands.MaintenanceAsync(runCancellation.Token);
    }

    Console.WriteLine("[Pipeline V2] Running the production pipeline locally.");
    return await commands.RunLocalAsync(publishAllTested, runCancellation.Token);
}
catch (OperationCanceledException) when (
    runBudget.IsCancellationRequested && !cancellation.IsCancellationRequested)
{
    Console.WriteLine(
        $"[Pipeline] Execution budget of {options.RunBudgetMinutes} minutes elapsed; " +
        "durable checkpoints remain available for recovery.");
    return 124;
}

static void ConfigureProxyEnvironment()
{
    var proxyUrl = Environment.GetEnvironmentVariable("HTTPS_PROXY")
        ?? Environment.GetEnvironmentVariable("https_proxy")
        ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
        ?? Environment.GetEnvironmentVariable("http_proxy");

    Console.WriteLine(string.IsNullOrWhiteSpace(proxyUrl)
        ? "[Proxy] No proxy environment variable detected."
        : "[Proxy] Proxy environment variable detected.");
}

static HttpClient CreateHttpClient(TimeSpan timeout)
{
    var proxyUrl = Environment.GetEnvironmentVariable("HTTPS_PROXY")
        ?? Environment.GetEnvironmentVariable("https_proxy")
        ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
        ?? Environment.GetEnvironmentVariable("http_proxy");

    var handler = new HttpClientHandler();
    if (!string.IsNullOrWhiteSpace(proxyUrl))
    {
        handler.UseProxy = true;
        handler.Proxy = new System.Net.WebProxy(proxyUrl)
        {
            BypassProxyOnLocal = false
        };
    }

    return new HttpClient(handler) { Timeout = timeout };
}

static async Task RunTelegramSmokeTestAsync()
{
    ConfigureProxyEnvironment();
    var token = TelegramBotConfiguration.Token;
    var rawChatId = TelegramBotConfiguration.ChatId;
    var normalizedChatId = TelegramBotConfiguration.NormalizeChatTarget(rawChatId);

    Console.WriteLine("════════════════════════════════════════");
    Console.WriteLine("[Telegram] Smoke Test Started");
    Console.WriteLine($"[Telegram] Token configured: {!string.IsNullOrWhiteSpace(token)}");
    Console.WriteLine($"[Telegram] Chat configured: {!string.IsNullOrWhiteSpace(rawChatId)}");
    Console.WriteLine($"[Telegram] Chat target configured: {!string.IsNullOrWhiteSpace(normalizedChatId)}");
    Console.WriteLine($"[Telegram] Target classification: {(TelegramBotConfiguration.UsesNumericChatId ? "numeric" : (TelegramBotConfiguration.UsesUsernameChatId ? "username" : "unknown"))}");
    Console.WriteLine("════════════════════════════════════════");

    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(rawChatId))
    {
        Console.WriteLine("[Telegram] Missing token or chat id. Set them in appsettings.json or environment variables.");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        var client = new TelegramBotClient(token, CreateHttpClient(TimeSpan.FromSeconds(60)));
        var me = await client.GetMe();
        Console.WriteLine($"[Telegram] Bot verified: @{me.Username}");

        var resolvedChat = await client.GetChat(normalizedChatId);
        Console.WriteLine($"[Telegram] Resolved chat: {resolvedChat.Title ?? resolvedChat.Username ?? "configured target"}");

        var message = await client.SendMessage(
            chatId: resolvedChat.Id.ToString(),
            text: "WeaveNode Telegram smoke test ✅"
        );

        Console.WriteLine($"[Telegram] Test message delivered. MessageId={message.MessageId}");
        Console.WriteLine("════════════════════════════════════════");
        Console.WriteLine("[Telegram] Smoke test passed");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Telegram] Smoke test failed: {ex.GetType().Name}");
        Console.WriteLine($"[Telegram] Expected numeric chat ID or a resolvable @username/channel link. {TelegramBotConfiguration.ExplainChatIdRequirement()}");
        Environment.ExitCode = 1;
    }
}
