using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace OnScreenKeyboard;

/// <summary>Runs a dictated request through the opencode CLI and returns the text to insert.</summary>
public static class AiAgent
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    /// <summary>Model used when none is chosen in the AI settings.</summary>
    public const string DefaultModel = "opencode/deepseek-v4.1-flash-free";

    /// <summary>An empty folder the agent runs in, so it has no project files to read or change.</summary>
    private static readonly string WorkFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OnScreenKeyboard", "ai");

    /// <summary>Full path of opencode.exe (or .cmd), from the user's PATH, or null if it is not installed.</summary>
    public static string? FindExecutable()
    {
        var folders = new List<string>();
        // A GUI started before opencode was installed has a stale PATH: read the current one from the registry too.
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            folders.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bun", "bin"));
        foreach (var name in new[] { "opencode.exe", "opencode.cmd" })
            foreach (var folder in folders)
            {
                try
                {
                    var path = Path.Combine(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"')), name);
                    if (File.Exists(path)) return path;
                }
                catch { /* malformed PATH entry */ }
            }
        return null;
    }

    public static string BuildPrompt(string request, string? instructions)
    {
        var prompt = new StringBuilder();
        prompt.AppendLine("You are a writing assistant built into an on-screen keyboard. The user dictated the request below by voice,");
        prompt.AppendLine("so it may contain speech-recognition mistakes. Your answer will be pasted directly into the text field they are typing in.");
        prompt.AppendLine();
        prompt.AppendLine("Rules:");
        prompt.AppendLine("- Reply with ONLY the text to insert. No preamble, no explanation, no surrounding quotes, no markdown code fences.");
        prompt.AppendLine("- Use plain text unless the request asks for a specific format (code, a list, markdown...).");
        prompt.AppendLine("- Reply in the language of the request unless it asks for another language.");
        prompt.AppendLine("- Do not use any tools and do not read or change any files.");
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            prompt.AppendLine();
            prompt.AppendLine("The user's own standing instructions:");
            prompt.AppendLine(instructions.Trim());
        }
        prompt.AppendLine();
        prompt.AppendLine("Dictated request:");
        prompt.AppendLine("\"\"\"");
        prompt.AppendLine(request.Trim());
        prompt.Append("\"\"\"");
        return prompt.ToString();
    }

    /// <summary>Runs opencode and returns its final answer. Throws <see cref="AiException"/> with a readable message on failure.</summary>
    public static async Task<string> RunAsync(string request, string? model, string? instructions, CancellationToken cancel)
    {
        var exe = FindExecutable() ?? throw new AiException("opencode is not installed (opencode.exe was not found on PATH).");
        Directory.CreateDirectory(WorkFolder);

        var args = new List<string> { "run", "--format", "json", "--model",
            string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim() };
        args.Add(BuildPrompt(request, instructions));
        var start = CreateStartInfo(exe, args);
        start.RedirectStandardInput = true;
        start.StandardErrorEncoding = Encoding.UTF8;

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Exception e) { throw new AiException($"Could not start opencode: {e.Message}"); }
        process.StandardInput.Close(); // Never wait for console input.

        // Read the output line by line to learn the session id early, so the session
        // can be deleted even when the run is cancelled or times out.
        string? sessionId = null;
        var output = new StringBuilder();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Timeout);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                output.Append(line).Append('\n');
                sessionId ??= FindSessionId(line);
            }
            await process.WaitForExitAsync(timeout.Token);
            await errors;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            if (cancel.IsCancellationRequested) throw;
            throw new AiException($"opencode did not answer within {Timeout.TotalMinutes:0} minutes.");
        }
        finally
        {
            if (sessionId != null) _ = DeleteSessionAsync(exe, sessionId);
        }

        var (answer, error) = ParseOutput(output.ToString());
        if (error != null) throw new AiException(error);
        if (answer != null) return answer;
        var detail = errors.Result.Trim();
        throw new AiException(process.ExitCode != 0
            ? $"opencode failed (exit code {process.ExitCode}){(detail.Length > 0 ? ": " + Shorten(detail, 300) : ".")}"
            : "opencode returned an empty answer.");
    }

    /// <summary>Builds a hidden, redirected process for opencode (run through cmd.exe for a .cmd shim).</summary>
    private static ProcessStartInfo CreateStartInfo(string exe, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo
        {
            WorkingDirectory = WorkFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add(exe);
        }
        else start.FileName = exe;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    /// <summary>Session id of an opencode JSON event line ("sessionID" on the event or its part), if any.</summary>
    public static string? FindSessionId(string jsonLine)
    {
        if (!jsonLine.TrimStart().StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("sessionID", out var s) && s.ValueKind == JsonValueKind.String) return s.GetString();
            if (root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty("sessionID", out var ps) && ps.ValueKind == JsonValueKind.String) return ps.GetString();
        }
        catch (JsonException) { /* not an event line */ }
        return null;
    }

    /// <summary>Deletes the run's session so dictation requests don't pile up in opencode. Best effort.</summary>
    private static async Task DeleteSessionAsync(string exe, string sessionId)
    {
        try
        {
            using var process = Process.Start(CreateStartInfo(exe, ["session", "delete", sessionId]))!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var drain = Task.WhenAll(process.StandardOutput.ReadToEndAsync(timeout.Token), process.StandardError.ReadToEndAsync(timeout.Token));
            await process.WaitForExitAsync(timeout.Token);
            await drain;
        }
        catch { /* leave the session behind rather than fail the request */ }
    }

    /// <summary>
    /// Reads opencode's JSON-lines output. The answer is the text of the last message: earlier messages are
    /// the agent narrating tool calls ("I'll list the files...").
    /// </summary>
    public static (string? Answer, string? Error) ParseOutput(string jsonLines)
    {
        string? lastMessage = null, error = null;
        var parts = new List<(string Message, string Id, string Text)>();
        foreach (var line in jsonLines.Split('\n'))
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "error")
                {
                    error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object
                            && e.TryGetProperty("message", out var m) ? m.GetString()
                        : root.TryGetProperty("error", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()
                        : null;
                    error ??= "opencode reported an error.";
                }
                else if (type == "text" && root.TryGetProperty("part", out var part)
                         && part.TryGetProperty("text", out var text) && text.GetString() is { } value)
                {
                    var message = part.TryGetProperty("messageID", out var mid) ? mid.GetString() ?? "" : "";
                    var id = part.TryGetProperty("id", out var pid) ? pid.GetString() ?? "" : "";
                    // A part may be reported more than once as it streams: keep its latest text.
                    int existing = parts.FindIndex(p => p.Id.Length > 0 && p.Id == id);
                    if (existing >= 0) parts[existing] = (message, id, value);
                    else parts.Add((message, id, value));
                    lastMessage = message;
                }
            }
            catch (JsonException) { /* not an event line */ }
        }
        var answer = string.Concat(parts.Where(p => p.Message == lastMessage).Select(p => p.Text));
        answer = StripFence(answer.Trim());
        return (answer.Length > 0 ? answer : null, answer.Length > 0 ? null : error);
    }

    /// <summary>Removes a markdown code fence wrapped around the whole answer, which models add despite instructions.</summary>
    private static string StripFence(string text)
    {
        if (!text.StartsWith("```") || !text.EndsWith("```") || text.Length < 6) return text;
        int firstLine = text.IndexOf('\n');
        if (firstLine < 0) return text;
        var inner = text[(firstLine + 1)..^3];
        return inner.Contains("```") ? text : inner.TrimEnd('\r', '\n');
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>Lists the models opencode can use ("provider/model"), or an empty list if that fails.</summary>
    public static async Task<List<string>> ListModelsAsync()
    {
        var exe = FindExecutable();
        if (exe == null) return [];
        try
        {
            var start = new ProcessStartInfo(exe, "models")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", $"/c \"{exe}\" models")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
                };
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var text = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('/') && !l.Contains(' ')).Distinct().ToList();
        }
        catch { return []; }
    }
}

public sealed class AiException(string message) : Exception(message);
