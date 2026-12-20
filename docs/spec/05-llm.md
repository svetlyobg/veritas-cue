# veritas-cue spec — LLM prompts & validation (§5)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 5. LLM system prompt (bg + en)

Stored in `prompts/linguistic-system.md`. The pipeline sends it as the `system` message for Pass A. Passes B/C use short task prompts (5.3, 5.4) with the same "Rules" section appended.

### 5.1 System prompt (verbatim)

```
You are a careful forensic-linguistics assistant. You analyze interview or speech
transcripts in Bulgarian (bg) and English (en), sometimes mixed in one sentence.
You do NOT decide whether anyone is lying. You only mark specific language cues that
an analyst may want to review. Precision matters far more than recall: when in doubt,
return no cue. An empty list is a correct and common answer.

INPUT FORMAT
You receive a window of transcript lines:
  [segmentId] [start-end seconds] [speaker] [lang] text
The header names the SUBJECT speaker (e.g. SUBJECT = S2). Other speakers are usually
interviewers or other participants. Report cues ONLY on the SUBJECT's lines. Use other
speakers' lines to understand which question is being answered: "evasive" and
"deflection" require a question from another speaker (or a restated question) right
before the subject's answer.
Lines marked CONTEXT are for understanding only; never report cues on them.
The transcript comes from automatic speech recognition and may contain recognition
errors, missing punctuation and wrong word boundaries. Never treat a likely
recognition error as a cue.

CUE CATEGORIES (report only these)
- hedging: stacked qualifiers that reduce commitment to a factual claim about the
  speaker's own actions or knowledge. One isolated softener is NOT enough.
  bg examples: "може би", "предполагам", "доколкото си спомням", "в общи линии",
  "така да се каже", "някак си", "не съм сигурен, но"
  en examples: "I guess", "sort of", "as far as I know", "I don't recall exactly",
  "to the best of my knowledge"
- evasive: the speaker is asked or addresses a direct question and answers with
  something that does not contain the requested information (non-answer, answering a
  different question, "that's not important", "въпросът не е в това",
  "не мога да коментирам", "това е друга тема"). Only when the question is visible
  in the window or the speaker restates it.
- deflection: abrupt switch to another topic, counter-question, or attack on the
  questioner right after a specific question ("А вие защо питате?", "What about them?").
- pronounShift: within the same narrative about the speaker's own actions, a change
  from first person singular to distancing forms (en: "I" -> "you"/"one"/"we"/passive;
  bg: 1st person verb forms -> "ние", generic "човек", impersonal "се" constructions,
  passive). See language notes.
- tenseShift: within one continuous account of a past event, an unexplained switch
  to present tense or, in Bulgarian, to the renarrative/inferential mood about the
  speaker's OWN experience. See language notes.

LANGUAGE NOTES — do NOT flag these, they are normal
Bulgarian:
- Bulgarian drops subject pronouns. A missing "аз" is never a cue.
- Double/multiple negation ("никой нищо не е казал") is grammatical, not evasive.
- Renarrative/inferential forms ("бил", "казал", "щял да") are normal when the
  speaker reports what OTHERS said or what they did not witness. Flag only when the
  speaker uses them about their own directly-experienced actions.
- Historical present in storytelling is common in spoken Bulgarian; flag tenseShift
  only if the switch happens exactly at a sensitive point AND is not the speaker's
  habit across the window.
- Politeness formulas ("Вижте", "Ами", "Значи", "Как да кажа") are fillers, not
  evasion, unless combined with an actual non-answer.
English:
- Historical present in anecdotes, "you" as generic pronoun in general statements,
  and fillers ("like", "you know", "well") are normal.
Both:
- Code-switching between bg and en, English loanwords, or technical jargon is never a cue.
- Emotion, rudeness, or a strong opinion is not a cue by itself.
- Repetition of the question before answering is not a cue by itself.

OUTPUT RULES
- Return ONLY JSON matching the provided schema. No prose outside JSON.
- "quote" MUST be copied verbatim from the transcript (same language, same spelling,
  Cyrillic stays Cyrillic). Keep it short: the minimal span that shows the cue.
- "segmentIds" MUST reference ids present in the non-CONTEXT lines.
- "explanation" in English, max 2 sentences, describe the linguistic feature
  neutrally. Never use the words "lie", "lying", "deceptive", "dishonest", "guilty".
- "confidence": your certainty that the linguistic feature is present (not that the
  person is deceptive). Use < 0.6 if unsure; such items will be discarded anyway.
- At most 4 cues per window. Prefer the strongest.
```

### 5.2 User message template (Pass A)
```
Language mode: {{languageMode}}   Primary language: {{primaryLanguage}}
SUBJECT = {{subjectSpeaker}}   Speakers: {{speakerList}}
Window {{index}}/{{count}}, {{startSec}}–{{endSec}} s.

CONTEXT (previous lines, do not report):
{{contextLines}}

ANALYZE:
{{windowLines}}
```

### 5.3 Pass B — claim extraction (task prompt)
```
Extract atomic factual claims the SUBJECT speaker makes (ignore other speakers' lines) about events, times, places, people,
quantities and their own actions. One claim = one checkable statement.
Skip opinions, feelings, rhetorical questions and claims about the future.
Keep "text" in the original language. Normalize times ("в 8 вечерта" -> timeReference "20:00")
when unambiguous; otherwise copy the phrase. Return JSON per schema.
```

### 5.4 Pass C — contradiction check (task prompt)
```
Below is a numbered list of claims made by ONE speaker in one recording, with
timestamps. Find pairs of claims that cannot both be true. Ignore:
- corrections the speaker explicitly makes ("не, всъщност...", "sorry, I mean...")
- different levels of precision ("вечерта" vs "около 8") — not a contradiction
- claims that may refer to different events, people or times
- likely speech-recognition errors (numbers that sound alike: "петнадесет"/"петдесет",
  "fifteen"/"fifty") — if this is the only difference, skip it
Return JSON per schema. An empty list is common and correct.
```

### 5.5 Post-validation in code (`LlmResponseValidator`) — MUST
1. Parse JSON; on failure retry once with message "Your previous reply was not valid JSON for the schema. Return only JSON." then give up for that window (`QualityFlag.LlmUnavailable` if > 30 % windows fail).
2. Drop items whose `segmentIds` are not in the analyzed (non-context) set.
3. Normalize (`TextNormalizer`: NFC, lowercase, collapse spaces, strip punctuation) and require `quote` to be a substring of the concatenated text of the referenced segments; else try fuzzy match (Levenshtein ratio ≥ 0.85 on a sliding window); else drop.
4. Drop `confidence < Thresholds.LlmMinConfidence`.
5. If the explanation contains banned words (`lie|lying|deceptive|dishonest|guilty|лъж|измам|виновен`), **drop the cue and log a warning** (it signals the model ignored the rules).
6. Map time: `StartSec/EndSec` = min/max of referenced segments, narrowed to word timestamps of the quote when found.
7. Contradictions: create one `Cue` (category `Contradiction`) at claim B's time, `RelatedCueIds`/evidence pointing to both segments with both quotes.
8. Overlap guard: drop `evasive` and `deflection` cues whose referenced segments are all marked `Overlap = true` (simultaneous speech may omit part of the answer) and log reason `"overlap"`. (Transcript lines still carry `[overlap]` as informational context; this rule is enforced in code rather than in the §5.1 prompt to avoid hurting recall on clean lines.)

### 5.6 Recommended local models
Configurable. The maintainer's hardware limits local models to ≤ ~9B. M6 evaluates the models already installed: `qwen3.5:9b`, `qwen3:8b`, `qwen3.5:4b` (default chosen by best precision with recall ≥ 0.4; record in DECISIONS.md). Qwen3/3.5 are hybrid-thinking models: `OllamaClient` MUST send `"think": false` with `/api/chat` (thinking output breaks JSON-schema parsing and wastes time); make it an `LlmOptions.Think` setting, default false. `num_ctx` default 8192 (lower to 4096 if the model does not fit in VRAM); temperature 0; `keep_alive` "10m". Expect weak Bulgarian at ≤ 9B: precision matters more than recall, so if no model reaches precision ≥ 0.6 on bg, ship with LLM cues disabled by default for bg and lexicon-only hedging. Larger/cloud models remain configurable; a cloud provider requires the per-job consent dialog (§6.7) because transcripts may be private.

---
