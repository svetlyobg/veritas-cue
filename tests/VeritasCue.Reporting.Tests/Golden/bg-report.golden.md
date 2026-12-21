# Analysis Report: Интервю: част 1?

- **Source:** `samples/synthetic_bg.mp4` (LocalFile)
- **Duration:** 01:35 (95.4 s)
- **Analyzed (UTC):** 2026-12-20 17:30:00 UTC
- **App Version:** `0.1.0` (schema `1.0`)
- **Languages:** `bg` (bg 94.0%, en 6.0%; code-switching: yes)
- **Models:** ASR: `ggml-large-v3-turbo-q5_0.bin` · Diarization: enabled (2 speakers)

> **Disclaimer:** These indicators reflect stress, hesitation, cognitive load or inconsistency. They are not proof of deception.

## Data Quality

- **Estimated SNR:** 21.4 dB
- **Quality Flags:** `Ok`
- **Baseline Window:** `[00:00.0–00:30.0]` (22.5 s of speech)
- **Baseline Stats:** F0 = 162.8 ± 11.2 Hz; RMS = -19.4 ± 2.8 dB; Rate = 4.15 ± 0.42 syl/s; Pause p95 = 0.68 s

## Speakers

Analyzed subject: **S2** (overlapping speech: 0.6 s).

| Speaker | Label | Speech % | Turns | Interruptions | F0 Median | Role |
|---------|-------|---------:|------:|--------------:|----------:|------|
| S1 | Интервюиращ | 29.7% | 4 | 0 | 118.4 Hz | — |
| S2 | — | 70.3% | 5 | 0 | 162.8 Hz | **Subject** |

## Cue Summary

| Category | Lane | Low | Medium | High | Total |
|----------|------|----:|-------:|-----:|------:|
| VocalPitch | Vocal | 0 | 1 | 0 | 1 |
| ResponseLatency | Pause | 0 | 1 | 0 | 1 |
| **Total** | | **0** | **2** | **0** | **2** |

## Cues (Chronological)

### [00:15.1–00:17.0] ResponseLatency (medium, conf 0.82)

**Delayed response after question** (`c0001`, source: `acoustic`, speaker: `S2`, related: `c0002`)

1.9 s latency after S1 question; baseline median is 0.6 s.

> "Доколкото си спомням, около вторник следобед." (`s0004`)

- Metrics (`s0004`): `latencySec=1.9`, `thresholdSec=1`

### [00:17.2–00:20.4] VocalPitch (medium, conf 0.79)

**Elevated vocal pitch** (`c0002`, source: `acoustic`, speaker: `S2`, related: `c0001`)

Median F0 rose to 218.5 Hz vs baseline 162.8 Hz (robust z = +3.6).

- Metrics (`s0004`): `baselineMedian=162.8`, `observed=218.5`, `robustZ=3.6`

## Contradiction Pairs

No contradiction pairs detected (LLM linguistic analysis was not run).

## Full Transcript

- `[00:00.0–00:03.8]` **S1 (Интервюиращ):** Добър ден, благодаря за поканата.
- `[00:04.1–00:09.2]` **S2 (subject):** Здравейте, радвам се да участвам в разговора.
- `[00:12.0–00:15.1]` **S1 (Интервюиращ):** Кога точно беше подписан договорът?
- `[00:17.0–00:22.4]` **S2 (subject):** Доколкото си спомням, около вторник следобед. ⚑ `(c0001:ResponseLatency, c0002:VocalPitch)`

## Method Notes & Limitations

### Configured Thresholds

- **Language Mode:** `AutoCodeSwitch`
- **Baseline Window:** 30.0 s
- **Denoise for ASR:** no
- **Vocal Pitch |z| ≥** 3 · **Vocal Energy |z| ≥** 3 · **Speech Rate |z| ≥** 2.5
- **Pause:** min 0.7 s, factor vs baseline p95 ≥ 1.5
- **Vision:** blink |z| ≥ 2.5, gaze shift ≥ 15°, head motion |z| ≥ 3
- **Linguistic (LLM):** min confidence 0.6, max cues/window 4

### Limitations

- All cues are statistical or linguistic indicators of stress, hesitation, cognitive load, or inconsistency relative to the speaker's own baseline; they cannot establish intent or truthfulness.
- Acoustic features are sensitive to microphone distance, background noise, and audio compression; low-SNR or clipped audio reduces confidence or disables energy cues.
- Automatic speech recognition and speaker diarization errors (especially during overlapping speech) can affect word timestamps, pause detection, and speaker attribution.
- Whisper tends to drop non-lexical filled pauses (e.g. "ъъъ"/"um"); filler detection therefore combines a bg/en lexicon with an acoustic fallback (150–600 ms flat-F0 voiced segments without words, confidence 0.4).
