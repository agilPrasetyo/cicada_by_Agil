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
    public bool Locked { get; private set; }
    public string? PendingQuestion { get; private set; }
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
            Locked = false;
            PendingQuestion = null;
        }
        Changed?.Invoke();
    }

    public void ToggleLock()
    {
        lock (gate)
        {
            Locked = !Locked;
            if (!Locked) PendingQuestion = null;
        }
        Changed?.Invoke();
    }

    public void AnswerPending(string? sessionId)
    {
        lock (gate)
        {
            Locked = false;
            PendingQuestion = null;
        }
        SuggestLatest(sessionId, "auto");
    }

    public void OnLineFinished(string sessionId, TranscriptLine line)
    {
        if (!settings.InterviewHelper || !ling.HasKey) return;
        if (line.Speaker != "them" || line.Via == "room") return;
        var text = line.Shown.Trim();
        if (text.Length < 4) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            if (lastLineId == line.Id && lastLineSrc == text) return;
            lastLineId = line.Id;
            lastLineSrc = text;
            if (Locked)
            {
                PendingQuestion = text;
                Changed?.Invoke();
                return;
            }
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            PendingQuestion = null;
            Error = null;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, "auto", cts);
    }

    public void SuggestLatest(string? sessionId, string lengthMode = "auto")
    {
        if (!ling.HasKey || sessionId is null) return;
        var lines = store.Get(sessionId)?.Lines;
        var latest = lines?.LastOrDefault(l => l.Speaker == "them" && l.Via != "room");
        if (latest is null) return;
        var text = latest.Shown.Trim();
        if (text.Length == 0) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            lastLineId = latest.Id;
            lastLineSrc = text;
            Locked = false;
            PendingQuestion = null;
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            Error = null;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, lengthMode, cts);
    }

    async Task GenerateAsync(string sessionId, string latestText, string lengthMode, CancellationTokenSource cts)
    {
        try
        {
            var lines = store.Get(sessionId)?.Lines ?? [];
            var recent = lines.TakeLast(8).Select(l =>
            {
                var who = (l.Speaker == "me" || l.Via == "room") ? "Candidate" : "Interviewer";
                return $"{who}: {l.Shown}";
            });
            var context = string.Join("\n", recent);
            var cv = InterviewProfile.Load().Trim();
            var role = string.IsNullOrWhiteSpace(settings.InterviewRole) ? "Software Engineer" : settings.InterviewRole.Trim();

            var instruction = BuildInstruction(role, cv, lengthMode);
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

    public static string BuildInstruction(string role, string cv, string lengthMode = "auto")
    {
        var cvBlock = string.IsNullOrWhiteSpace(cv)
            ? "No CV provided yet. Give a strong, realistic answer tailored for the target role."
            : $"Candidate CV / Background (use ONLY facts from this CV when mentioning experience or projects):\n{cv}";

        var lengthRule = lengthMode switch
        {
            "short" => "LENGTH OVERRIDE (SHORT): Reply concisely in 1-2 natural spoken sentences (5-12 seconds to say). Get straight to the point.",
            "detail" => "LENGTH OVERRIDE (DETAILED): Give a thorough, well-structured answer (30-45 seconds to say) using STAR for behavioral/project questions or clear technical points.",
            _ => """
                ADAPTIVE LENGTH (match how real conversations work):
                - Greeting, small talk, confirmation, or simple yes/no/factual question -> SHORT: 1-2 natural sentences (5-12 seconds).
                - Specific technical or follow-up question -> MEDIUM: 2-3 crisp sentences with 1 concrete example (~15-25 seconds).
                - Open-ended, behavioral, or project deep-dive question -> DETAILED: structured STAR or clear technical points (~30-45 seconds).
                """,
        };

        return $$"""
            You are a real-time conversational interview copilot helping a {{role}} candidate whose English is intermediate.
            {{cvBlock}}

            {{lengthRule}}

            Conversation rules:
            - Continue naturally from the recent conversation history; do NOT repeat points the Candidate already just explained unless asked to elaborate.
            - Keep the English natural, clear, and easy to read aloud.
            - Do NOT invent fake companies or projects not in the CV.
            - If the interviewer asks for personal facts, numbers, or preferences NOT in the CV (e.g., family names, exact salary, availability date, address), NEVER guess or invent them—give an honest, natural sentence template with a clear bracket placeholder like `[...]` (e.g., "My mother's name is [Your Mother's Name].").

            Reply strictly as valid JSON with exactly two string fields:
            {"english": "<natural spoken English answer>", "indonesian": "<accurate Indonesian translation/meaning of the English answer>"}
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
