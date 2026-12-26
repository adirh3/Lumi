using System.Text;
using System.Text.Json;

namespace Lumi.Services.LocalApi;

internal static class LumiCommand
{
    private const string Usage = """
        lumi ask [--project NAME] [--agent NAME] [--session ID] [--json | --jsonl] [--wait] [MESSAGE]
        lumi acp

        Open Lumi, create a key in Settings > Permissions > Programmatic access, and set LUMI_API_TOKEN.
        To use a port other than 8250, set LUMI_API_PORT. Piped text is appended to MESSAGE.
        --json returns the reply and sessionId. --jsonl also streams progress.
        --wait lets you answer requests in Lumi instead of failing on interaction_required.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            if (args is [_, "--help" or "-h"])
            {
                output.WriteLine(Usage);
                return 0;
            }
            using var client = new LocalChatClient();
            if (args[0] == "acp")
            {
                if (args.Length != 1)
                    throw new ArgumentException(Usage);
                await new AcpAgent(client, output).RunAsync(input, stop.Token);
                return 0;
            }

            string? project = null, agent = null;
            Guid? sessionId = null;
            var json = false;
            var jsonl = false;
            var wait = false;
            var parts = new List<string>();
            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--json": json = true; break;
                    case "--jsonl": jsonl = true; break;
                    case "--wait": wait = true; break;
                    case "--project": project = Value(); break;
                    case "--agent": agent = Value(); break;
                    case "--session":
                        sessionId = Guid.TryParse(Value(), out var id) ? id : throw new ArgumentException("Expected a session ID.");
                        break;
                    case "--":
                        parts.AddRange(args[(i + 1)..]);
                        i = args.Length;
                        break;
                    default:
                        if (args[i].StartsWith('-'))
                            throw new ArgumentException($"Unknown option: {args[i]}\n{Usage}");
                        parts.Add(args[i]);
                        break;
                }
                string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i] : throw new ArgumentException($"Missing value for {args[i]}.");
            }
            var message = string.Join(' ', parts);
            if (Console.IsInputRedirected && await input.ReadToEndAsync(stop.Token) is { Length: > 0 } stdin)
                message = message.Length == 0 ? stdin : $"{message}\n\n{stdin}";
            if (string.IsNullOrWhiteSpace(message) || (json && jsonl))
                throw new ArgumentException(Usage);

            var reply = await client.AskAsync(new(message, sessionId, project, agent, WaitForInput: wait),
                jsonl ? update => output.WriteLine(JsonSerializer.Serialize(update, LocalChatJson.Default.LocalChatUpdate)) : null,
                stop.Token);
            if (jsonl)
                output.WriteLine(reply.AsResultEvent());
            else
                output.WriteLine(json ? JsonSerializer.Serialize(reply, LocalChatJson.Default.LocalChatReply) : reply.Text);
            return reply.StopReason == "cancelled" ? 130 : 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) when (ex is LocalApiException or HttpRequestException or IOException or JsonException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex switch
            {
                LocalApiException api => $"{api.Code}: {api.Message}",
                HttpRequestException => "Could not reach Lumi. Open it and check Programmatic access and LUMI_API_PORT.",
                _ => ex.Message
            });
            return ex is ArgumentException ? 2 : 1;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }
}
