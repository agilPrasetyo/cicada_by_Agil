using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cicada;

public static class InterviewProfile
{
    public static string Load()
    {
        try
        {
            return File.Exists(Paths.CvProfile) ? File.ReadAllText(Paths.CvProfile) : "";
        }
        catch (Exception e)
        {
            Log.Debug($"interview: failed to read cv-profile ({e.GetType().Name})");
            return "";
        }
    }

    public static void Save(string text)
    {
        try
        {
            Directory.CreateDirectory(Paths.Root);
            File.WriteAllText(Paths.CvProfile, text);
        }
        catch (Exception e)
        {
            Log.Debug($"interview: failed to save cv-profile ({e.GetType().Name})");
        }
    }
}

public sealed class InterviewHelper
{
    public enum State { Idle, Thinking, Failed }

    readonly LingClient ling;
    readonly SessionStore store;
    readonly AppSettings settings;
    readonly object gate = new();
    CancellationTokenSource? inFlight;
    string? lastLineId;
    string? lastLineSrc;

    public State Status { get; private set; } = State.Idle;
    public string? Question { get; private set; }
    public string? AnswerEn { get; private set; }
    public string? MeaningId { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public InterviewHelper(LingClient ling, SessionStore store, AppSettings settings)
    {
        this.ling = ling;
        this.store = store;
        this.settings = settings;
    }

    public void Reset()
    {
        lock (gate)
        {
            inFlight?.Cancel();
            inFlight?.Dispose();
            inFlight = null;
            lastLineId = null;
            lastLineSrc = null;
            Status = State.Idle;
            Question = null;
            AnswerEn = null;
            MeaningId = null;
            Error = null;
        }
        Changed?.Invoke();
    }

    public void OnLineFinished(string sessionId, TranscriptLine line)
    {
        if (!settings.InterviewHelper || !ling.HasKey) return;
        if (line.Speaker != "them") return;
        var text = line.Shown.Trim();
        if (text.Length < 4) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            if (lastLineId == line.Id && lastLineSrc == text) return;
            lastLineId = line.Id;
            lastLineSrc = text;
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            Error = null;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, cts);
    }

    public void SuggestLatest(string? sessionId)
    {
        if (!ling.HasKey || sessionId is null) return;
        var lines = store.Get(sessionId)?.Lines;
        var latest = lines?.LastOrDefault(l => l.Speaker == "them");
        if (latest is null) return;
        var text = latest.Shown.Trim();
        if (text.Length == 0) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            lastLineId = latest.Id;
            lastLineSrc = text;
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            Error = null;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, cts);
    }

    async Task GenerateAsync(string sessionId, string latestText, CancellationTokenSource cts)
    {
        try
        {
            var lines = store.Get(sessionId)?.Lines ?? [];
            var recent = lines.TakeLast(5).Select(l => $"{(l.Speaker == "me" ? "Candidate" : "Interviewer")}: {l.Shown}");
            var context = string.Join("\n", recent);
            var cv = InterviewProfile.Load().Trim();
            var role = string.IsNullOrWhiteSpace(settings.InterviewRole) ? "Software Engineer" : settings.InterviewRole.Trim();

            var instruction = BuildInstruction(role, cv);
            var content = $"Recent conversation:\n{context}\n\nLatest interviewer statement to respond to:\n\"{latestText}\"";

            var reply = await ling.Chat(content, instruction, Priority.Translate, json: true, maxTokens: 900, timeout: 30, cancel: cts.Token);
            if (cts.IsCancellationRequested) return;

            var (en, id) = ParseReply(reply);
            lock (gate)
            {
                if (inFlight != cts) return;
                Status = State.Idle;
                AnswerEn = en;
                MeaningId = id;
                Error = null;
            }
            Changed?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Debug($"interview: generate failed ({e.GetType().Name}: {e.Message})");
            lock (gate)
            {
                if (inFlight != cts) return;
                Status = State.Failed;
                Error = e.Message;
            }
            Changed?.Invoke();
        }
    }

    public static string BuildInstruction(string role, string cv)
    {
        var cvBlock = string.IsNullOrWhiteSpace(cv)
            ? "No CV provided yet. Give a strong, realistic answer tailored for the target role."
            : $"Candidate CV / Background (use ONLY facts from this CV when mentioning experience or projects):\n{cv}";

        return $$"""
            You are a real-time interview copilot helping a {{role}} candidate whose English is intermediate.
            {{cvBlock}}

            Given the interviewer's latest statement, write a detailed, well-structured spoken answer in natural English:
            - Use STAR (Situation, Task, Action, Result) for behavioral/experience questions, or clear structured technical points for technical questions.
            - Keep the English natural, clear, and easy to read aloud in 30-45 seconds (short clear sentences or crisp bullet points).
            - Do NOT invent fake companies or projects not in the CV.
            - If the interviewer only made a brief greeting or filler remark, provide a polite, natural short response.

            Reply strictly as valid JSON with exactly two string fields:
            {"english": "<structured English answer>", "indonesian": "<accurate Indonesian translation/meaning of the English answer>"}
            """;
    }

    public static (string English, string Indonesian) ParseReply(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        try
        {
            var node = JsonNode.Parse(text);
            var en = node?["english"]?.GetValue<string>()?.Trim();
            var id = node?["indonesian"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(en)) return (en, id ?? "");
        }
        catch (JsonException) { }
        return (text, "");
    }
}
