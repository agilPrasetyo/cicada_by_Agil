package cicada

import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger

object InterviewProfile {
    fun load(): String = try {
        if (Paths.cvProfile.isFile) Paths.cvProfile.readText() else ""
    } catch (e: Exception) {
        Log.d("interview: failed to read cv-profile (${e.javaClass.simpleName})")
        ""
    }

    fun save(text: String) {
        try {
            Paths.root.mkdirs()
            Paths.cvProfile.writeText(text)
        } catch (e: Exception) {
            Log.d("interview: failed to save cv-profile (${e.javaClass.simpleName})")
        }
    }
}

class InterviewHelper(
    private val ling: LingClient,
    private val store: SessionStore,
    private val settings: AppSettings,
    private val changed: () -> Unit,
) {
    enum class State { IDLE, THINKING, FAILED }

    private val gate = Any()
    private val pool = Executors.newCachedThreadPool { r -> Thread(r, "Interview").apply { isDaemon = true } }
    private val generation = AtomicInteger(0)
    private var lastLineId: String? = null
    private var lastLineSrc: String? = null

    @Volatile var status = State.IDLE; private set
    @Volatile var question: String? = null; private set
    @Volatile var answerEn: String? = null; private set
    @Volatile var meaningId: String? = null; private set
    @Volatile var error: String? = null; private set
    @Volatile var locked: Boolean = false; private set
    @Volatile var autoLock: Boolean = true
    @Volatile var pendingQuestion: String? = null; private set

    fun reset() {
        generation.incrementAndGet()
        synchronized(gate) {
            lastLineId = null
            lastLineSrc = null
            status = State.IDLE
            question = null
            answerEn = null
            meaningId = null
            error = null
            locked = false
            pendingQuestion = null
        }
        changed()
    }

    fun toggleLock() {
        synchronized(gate) {
            locked = !locked
            if (!locked) pendingQuestion = null
        }
        changed()
    }

    fun answerPending(sessionId: String?) {
        synchronized(gate) {
            locked = false
            pendingQuestion = null
        }
        suggestLatest(sessionId, "auto")
    }

    fun onLineFinished(sessionId: String, line: TranscriptLine) {
        if (!settings.interviewHelper || !ling.hasKey) return
        if (line.speaker != "them" || line.via == "room") return
        val text = line.shown.trim()
        if (text.length < 4) return

        val gen: Int
        synchronized(gate) {
            if (lastLineId == line.id && lastLineSrc == text) return
            lastLineId = line.id
            lastLineSrc = text
            if (locked) {
                pendingQuestion = text
                changed()
                return
            }
            gen = generation.incrementAndGet()
            status = State.THINKING
            question = text
            pendingQuestion = null
            error = null
        }
        changed()
        pool.execute { generate(sessionId, text, "auto", gen) }
    }

    fun suggestLatest(sessionId: String?, lengthMode: String = "auto") {
        if (!ling.hasKey || sessionId == null) return
        val latest = store.get(sessionId)?.lines?.lastOrNull { it.speaker == "them" && it.via != "room" } ?: return
        val text = latest.shown.trim()
        if (text.isEmpty()) return

        val gen: Int
        synchronized(gate) {
            lastLineId = latest.id
            lastLineSrc = text
            locked = false
            pendingQuestion = null
            gen = generation.incrementAndGet()
            status = State.THINKING
            question = text
            error = null
        }
        changed()
        pool.execute { generate(sessionId, text, lengthMode, gen) }
    }

    private fun generate(sessionId: String, latestText: String, lengthMode: String, gen: Int) {
        try {
            val lines = store.get(sessionId)?.lines ?: emptyList()
            val recent = lines.takeLast(8).joinToString("\n") { l ->
                val who = if (l.speaker == "me" || l.via == "room") "Candidate" else "Interviewer"
                "$who: ${l.shown}"
            }
            val cv = InterviewProfile.load().trim()
            val role = settings.interviewRole.trim().ifEmpty { "Software Engineer" }
            val instruction = buildInstruction(role, cv, lengthMode)
            val content = "Recent conversation:\n$recent\n\nLatest interviewer statement to respond to:\n\"$latestText\""

            val reply = ling.chat(content, instruction, Priority.Translate, json = true, maxTokens = 900, timeout = 30.0)
            if (generation.get() != gen) return

            val (en, id) = parseReply(reply)
            synchronized(gate) {
                if (generation.get() != gen) return
                status = State.IDLE
                answerEn = en
                meaningId = id
                error = null
                if (autoLock) locked = true
            }
            changed()
        } catch (e: Exception) {
            Log.d("interview: generate failed (${e.javaClass.simpleName}: ${e.message})")
            synchronized(gate) {
                if (generation.get() != gen) return
                status = State.FAILED
                error = e.message ?: e.javaClass.simpleName
            }
            changed()
        }
    }

    companion object {
        fun buildInstruction(role: String, cv: String, lengthMode: String = "auto"): String {
            val cvBlock = if (cv.isBlank()) {
                "No CV provided yet. Give a strong, realistic answer tailored for the target role."
            } else {
                "Candidate CV / Background (use ONLY facts from this CV when mentioning experience or projects):\n$cv"
            }

            val lengthRule = when (lengthMode) {
                "short" -> "LENGTH OVERRIDE (SHORT): Reply concisely in 1-2 natural spoken sentences (5-12 seconds to say). Get straight to the point."
                "detail" -> "LENGTH OVERRIDE (DETAILED): Give a thorough, well-structured answer (30-45 seconds to say) using STAR for behavioral/project questions or clear technical points."
                else -> """
                    ADAPTIVE LENGTH (match how real conversations work):
                    - Greeting, small talk, confirmation, or simple yes/no/factual question -> SHORT: 1-2 natural sentences (5-12 seconds).
                    - Specific technical or follow-up question -> MEDIUM: 2-3 crisp sentences with 1 concrete example (~15-25 seconds).
                    - Open-ended, behavioral, or project deep-dive question -> DETAILED: structured STAR or clear technical points (~30-45 seconds).
                """.trimIndent()
            }

            return """
                You are a real-time conversational interview copilot helping a $role candidate whose English is intermediate.
                $cvBlock

                $lengthRule

                Conversation rules:
                - Continue naturally from the recent conversation history; do NOT repeat points the Candidate already just explained unless asked to elaborate.
                - Keep the English natural, clear, and easy to read aloud.
                - Do NOT invent fake companies or projects not in the CV.
                - If the interviewer asks for personal facts, numbers, or preferences NOT in the CV (e.g., family names, exact salary, availability date, address), NEVER guess or invent them—give an honest, natural sentence template with a clear bracket placeholder like `[...]` (e.g., "My mother's name is [Your Mother's Name].").

                Reply strictly as valid JSON with exactly two string fields:
                {"english": "<natural spoken English answer>", "indonesian": "<accurate Indonesian translation/meaning of the English answer>"}
            """.trimIndent()
        }

        fun parseReply(raw: String): Pair<String, String> {
            var text = raw.trim()
            if (text.startsWith("```")) {
                val nl = text.indexOf('\n')
                if (nl >= 0) text = text.substring(nl + 1)
                if (text.endsWith("```")) text = text.dropLast(3)
                text = text.trim()
            }
            val parsed = Json.parseObject(text)
            val en = parsed?.get("english").str()?.trim()
            val id = parsed?.get("indonesian").str()?.trim()
            if (!en.isNullOrEmpty()) return en to (id ?: "")
            return text to ""
        }
    }
}
