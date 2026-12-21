# Analysis Report: Quarterly Review Q&A

- **Source:** `https://youtu.be/synthetic123` (YouTube)
- **Duration:** 03:05 (185.0 s)
- **Analyzed (UTC):** 2026-12-20 17:30:00 UTC
- **App Version:** `0.1.0` (schema `1.0`)
- **Languages:** `en` (en 100.0%; code-switching: no)
- **Models:** ASR: `ggml-large-v3-turbo-q5_0.bin` · Diarization: enabled (2 speakers) · LLM: `ollama/qwen2.5:7b-instruct`

> **Disclaimer:** These indicators reflect stress, hesitation, cognitive load or inconsistency. They are not proof of deception.

## Data Quality

- **Estimated SNR:** 11.2 dB
- **Quality Flags:** `SubjectUncertain`, `LowSnr`, `ShortBaseline`
- **Baseline Window:** `[00:00.0–03:05.0]` (62.0 s of speech)
- **Baseline Notice:** Whole-recording robust statistics were used as a fallback because insufficient clean baseline speech was available in the initial window.
- **Baseline Stats:** F0 = 134.2 ± 9.5 Hz; RMS = -21.0 ± 3.1 dB; Rate = 3.80 ± 0.35 syl/s; Pause p95 = 0.75 s

## Speakers

Analyzed subject: **S1 (Lead)** (overlapping speech: 2.1 s) — *subject selection was close (< 5% margin); verify speaker assignment*.

| Speaker | Label | Speech % | Turns | Interruptions | F0 Median | Role |
|---------|-------|---------:|------:|--------------:|----------:|------|
| S1 | Lead | 51.0% | 6 | 0 | 134.2 Hz | **Subject** |
| S2 | Host | 49.0% | 6 | 0 | 198.0 Hz | — |

## Cue Summary

| Category | Lane | Low | Medium | High | Total |
|----------|------|----:|-------:|-----:|------:|
| Pause | Pause | 1 | 0 | 0 | 1 |
| Hedging | Linguistic | 1 | 0 | 0 | 1 |
| Contradiction | Contradiction | 0 | 0 | 1 | 1 |
| **Total** | | **2** | **0** | **1** | **3** |

## Cues (Chronological)

### [00:44.5–00:45.8] Pause (low, conf 0.55)

**Unusually long pause** (`c0001`, source: `acoustic`, speaker: `S1 (Lead)`, related: `c0002`, `c0003`)

1.3 s pause before answer; baseline p95 is 0.75 s.

- Metrics (`s0003`): `baselineP95=0.75`, `pauseSec=1.3`

### [00:45.8–00:51.0] Hedging (low, conf 0.74)

**Hedging qualifier** (`c0002`, source: `llm`, speaker: `S1 (Lead)`, related: `c0001`, `c0003`)

The phrase 'As far as I recall' qualifies certainty about the timeline.

> "As far as I recall, we had to postpone the launch until Wednesday." (`s0003`)

### [00:45.8–00:51.0] Contradiction (high, conf 0.86)

**Temporal inconsistency on release date** (`c0003`, source: `llm`, speaker: `S1 (Lead)`, related: `c0001`, `c0002`)

First stated the release shipped on Monday morning, later stated the launch was postponed until Wednesday.

> "We shipped the release on Monday morning with zero blockers." (`s0001`)

> "As far as I recall, we had to postpone the launch until Wednesday." (`s0003`)

## Contradiction Pairs

### `c0003` — Temporal inconsistency on release date (high, conf 0.86)

First stated the release shipped on Monday morning, later stated the launch was postponed until Wednesday.

1. [00:02.0–00:06.5] (`s0001`): "We shipped the release on Monday morning with zero blockers."
2. [00:45.8–00:51.0] (`s0003`): "As far as I recall, we had to postpone the launch until Wednesday."

## Full Transcript

- `[00:02.0–00:06.5]` **S1 (Lead, subject):** We shipped the release on Monday morning with zero blockers. ⚑ `(c0003:Contradiction)`
- `[00:40.0–00:44.5]` **S2 (Host):** Did any migration scripts fail during rollout?
- `[00:45.8–00:51.0]` **S1 (Lead, subject):** _[overlap]_ As far as I recall, we had to postpone the launch until Wednesday. ⚑ `(c0001:Pause, c0002:Hedging, c0003:Contradiction)`

## Method Notes & Limitations

### Configured Thresholds

- **Language Mode:** `En`
- **Baseline Window:** 30.0 s
- **Denoise for ASR:** yes
- **Vocal Pitch |z| ≥** 3 · **Vocal Energy |z| ≥** 3 · **Speech Rate |z| ≥** 2.5
- **Pause:** min 0.7 s, factor vs baseline p95 ≥ 1.5
- **Vision:** blink |z| ≥ 2.5, gaze shift ≥ 15°, head motion |z| ≥ 3
- **Linguistic (LLM):** min confidence 0.6, max cues/window 4

### Limitations

- All cues are statistical or linguistic indicators of stress, hesitation, cognitive load, or inconsistency relative to the speaker's own baseline; they cannot establish intent or truthfulness.
- Acoustic features are sensitive to microphone distance, background noise, and audio compression; low-SNR or clipped audio reduces confidence or disables energy cues.
- Automatic speech recognition and speaker diarization errors (especially during overlapping speech) can affect word timestamps, pause detection, and speaker attribution.
- Whisper tends to drop non-lexical filled pauses (e.g. "ъъъ"/"um"); filler detection therefore combines a bg/en lexicon with an acoustic fallback (150–600 ms flat-F0 voiced segments without words, confidence 0.4).
