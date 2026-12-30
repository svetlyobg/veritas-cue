# veritas-cue spec — Edge cases & error handling (§6)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 6. Edge cases & error handling

### 6.1 Error model
- Services throw typed exceptions deriving from `VeritasCueException(string userMessage, string? technicalDetail)`: `ToolNotFoundException`, `ToolFailedException(exitCode, stderrTail)`, `MediaInvalidException`, `NoAudioStreamException`, `ModelNotFoundException`, `LlmUnavailableException`, `StageFailedException(stage, inner)`.
- Pipeline policy: stages 0–3 failing → job fails. Stages 4/5/6 failing → stage `Failed`, report still produced with `Quality` flag and a banner ("Linguistic analysis unavailable: Ollama not reachable at …").
- UI shows `userMessage`; "Details" expander shows technical detail + log file path (`%LOCALAPPDATA%\VeritasCue\logs\vcue-<date>.log`, Serilog rolling daily, 14 files).

### 6.2 Input & media
| Case | Handling |
|------|----------|
| Unsupported extension | Reject before probe. Allowed: `.mp4 .mov .mkv .webm` (case-insensitive). |
| File is not media / corrupt | `ffprobe` non-zero → `MediaInvalidException`. |
| **No audio stream** | `probe.HasAudio == false` → stop: "No audio track found". Vision-only analysis is not offered in MVP. |
| Silent audio (`NoSpeech`) | VAD speech < 5 s total → report with `NoSpeech`, skip 3–6. |
| Very long media (> 3 h) | Warn with estimated time; allow. |
| Audio stream selection | Pick default/first audio stream; settings allow `-map 0:a:<n>`. |
| Variable frame rate / rotation | Vision uses `VideoCapture.Get(PosMsec)` for time, not frame index. |
| Path with Cyrillic / spaces | Always `ProcessStartInfo.ArgumentList` (never a concatenated `Arguments` string). |
| ffmpeg extraction command | `ffmpeg -hide_banner -nostdin -y -i <in> -map 0:a:0 -vn -ac 1 -ar 16000 -c:a pcm_s16le -progress pipe:1 -nostats <out>.wav`; denoised variant adds `-af "highpass=f=80,lowpass=f=7800,afftdn=nf=-25"`. |

### 6.3 YouTube / yt-dlp
- Command: `yt-dlp --no-playlist --no-progress --newline --encoding utf-8 --ffmpeg-location <tools> --js-runtimes deno:<tools>\deno.exe -f "bv*[height<=720]+ba/b[height<=720]" --merge-output-format mkv -o "<jobdir>\source.%(ext)s" --print-json <url>`.
  - The `--js-runtimes` flag syntax MUST be verified against `yt-dlp --help` of the downloaded version in Milestone 2 (spike); record in DECISIONS.md.
- Env for the process: `PYTHONIOENCODING=utf-8`, `PYTHONUTF8=1`.
- Validate URL host in `{youtube.com, www.youtube.com, m.youtube.com, youtu.be, music.youtube.com}`; strip `list=` param.
- Errors to map: exit ≠ 0 + stderr contains `Sign in to confirm` / `Private video` / `Video unavailable` / `HTTP Error 429` → specific user messages. Suggest `yt-dlp -U` via a Settings button "Update yt-dlp" (runs `yt-dlp.exe -U`).
- Legal note in README: user is responsible for rights to analyze downloaded content.

### 6.4 UTF‑8 / Cyrillic across boundaries
- **Whisper.net**: model path and returned text are marshaled by the library. Our code never calls whisper.dll directly in MVP.
- If any custom P/Invoke is added later: use `[LibraryImport(..., StringMarshalling = StringMarshalling.Utf8)]`, never `CharSet.Ansi`/`Auto`; for returned `const char*` use `Marshal.PtrToStringUTF8`.
- **Token splitting risk**: Whisper BPE tokens can split a multi-byte Cyrillic character; per-token strings may then contain `U+FFFD`. `WordAssembler` MUST: (a) build words from tokens by concatenation, (b) if any resulting word contains `U+FFFD`, fall back to the segment text and distribute word timestamps proportionally by character count across whitespace-split words, and set word `Probability` = segment average. Unit test with a recorded Bulgarian fixture. **Spike in Milestone 3:** check whether Whisper.net 1.9.6 token text exhibits this for `bg`; record result.
- Subprocess output: `StandardOutputEncoding = StandardErrorEncoding = new UTF8Encoding(false)`.
- Console (Cli): `Console.OutputEncoding = Encoding.UTF8` at startup.
- Files: UTF‑8 without BOM everywhere; Markdown export too.
- Normalization: apply `string.Normalize(NormalizationForm.FormC)` to all transcript text before storage and comparison.
- Fonts: UI uses `Segoe UI Variable` / `Segoe UI` (full Cyrillic). Don't ship custom fonts without Cyrillic.

### 6.5 Language detection & code-switching
- `LanguageMode.Bg|En`: pass language to Whisper (`WithLanguage("bg"|"en")`).
- `Auto`: `WithLanguageDetection()`; restrict result to {bg, en}; if detected other with p < 0.5, choose higher of bg/en probability; if a non-bg/en language is clearly detected, warn and continue.
- `AutoCodeSwitch` (default): split audio into VAD chunks of 10–30 s (cut at pauses ≥ 300 ms), detect language per chunk, transcribe each chunk with its detected language, then offset timestamps. Segment `Language` = chunk language, overridden by `LanguageHeuristics` script ratio (> 70 % Cyrillic letters → bg; > 70 % Latin → en).
- Whisper tends to *translate* when forced to the wrong language — never force a single language in `AutoCodeSwitch` mode.
- Initial prompt (Whisper `WithPrompt`): for bg, a short Cyrillic sentence with punctuation, e.g. `"Добър ден. Това е интервю на български език."`, to bias towards Cyrillic output and punctuation.

### 6.6 Acoustic analysis edge cases
- **Baseline**: first `BaselineSec` (default 30) seconds **of detected speech** (not wall time), starting after the first 2 s of speech (skip greetings onset). If speech in the video < 15 s within the first 25 % of duration → `IsFallback = true`, use whole-recording robust stats and add `ShortBaseline`. User can override baseline window in the UI (drag on timeline) → re-runs stages 4, 5, 7.
- **Robust z-scores** (median/MAD), never mean/std. MAD floor: F0 5 Hz, RMS 1.5 dB, rate 0.3 syl/s to avoid z explosions.
- **Noise**: `SnrEstimator` < 10 dB → `LowSnr`, all acoustic cue confidences × 0.5, energy cues disabled. Transcription uses the denoised wav when `Denoise=true` or SNR < 10 dB; acoustic features always from the raw wav.
- **Clipping**: > 0.1 % samples at |x| ≥ 0.99 → `Clipping`; energy cues disabled.
- **Pitch octave errors**: discard F0 values outside [0.5×, 2×] the running median of last 0.5 s.
- **Pauses**: only gaps between words of the *same* speaker turn (no turn detection in MVP → any gap inside a segment or between consecutive segments with < 3 s gap); pause cue if `gap ≥ max(MinPauseSec, PauseVsBaselineFactor × baseline.PauseP95)`. Gaps > 5 s are "silence", not cues.
- **Speech rate**: syllables from words; bg syllable count = number of vowels `[аъоуеиюя]` (+ `ѝ`), en = vowel-group heuristic with silent-e rule. Windows with < 2 s voiced speech skipped.
- **Multiple speakers** (with diarization, default): all acoustic features, the baseline and cues use **only the subject's turns**. Baseline = first `BaselineSec` of the subject's speech. Pauses are measured only inside subject turns. Segments with `Overlap = true` are excluded from acoustic cues.
- **Response latency**: gap between the end of another speaker's turn and the start of the subject's next turn. `ResponseLatency` cue if gap ≥ max(1.0 s, `PauseVsBaselineFactor` × subject's baseline median response latency) and the other speaker's turn ended with a question (`?` in the transcript or a rising-F0 final 300 ms) — otherwise not a cue. Needs ≥ 3 measured latencies in the baseline window, else only the absolute 1.0 s rule with confidence × 0.5. Negative gaps (interruptions/overlap) are not cues.
- **Diarization disabled or failed** (`DiarizationUnavailable`): fall back to the F0 heuristic `MultipleSpeakersSuspected` (k-means k=2 on 10 s window F0 medians, clusters > 40 Hz apart, ≥ 20 % each) and manual `SubjectRanges`; without user action the report shows a prominent warning.
- `SubjectRanges` (manual), when set, override the subject's turns from diarization (consistent with D9).

### 6.7 LLM edge cases
- Windows: ~60 s or ≤ 1,200 tokens (estimate chars/3.5 for Cyrillic, chars/4 for Latin), aligned to segment boundaries, with 2 previous segments as CONTEXT.
- Claims pass: same windows. Contradiction pass: all claims in one call if ≤ 150 claims; else blocks of 150 with 50 overlapping, compared pairwise by block.
- Ollama not running: `GET /api/tags` health check before stage 6; failure → stage `Skipped` with `LlmUnavailable`; lexicon-only hedging cues are still emitted (`CueSource.Lexicon`, confidence 0.5, severity Low).
- Model not pulled: `/api/tags` lacks model → message "Run: ollama pull <model>".
- Timeouts: per call 120 s (configurable), Polly-free simple retry: 2 retries with 2 s/8 s backoff for transient HTTP (5xx, 408, connection refused) — implement with a small helper, no extra package.
- Cloud API keys: stored DPAPI-encrypted; never logged; `LlmSettingsSnapshot` excludes the key; report never contains endpoints with credentials.
- Privacy: when provider is not local, show a confirmation dialog the first time per job: "Transcript text will be sent to <host>."

### 6.8 Vision edge cases
- No face in > 50 % of samples → `NoFace`, no vision cues. Multiple faces → track the largest face whose center is nearest the previous subject box (IoU tracking); flag `MultipleFaces`.
- Low resolution (face box < 80 px tall) → disable blink cues (EAR unreliable).
- Glasses/occlusion: EAR distribution bimodality check; if not bimodal in baseline → disable blink cues for the job.
- Document clearly: gaze is approximate; blink detection at 10 fps misses very short blinks.

### 6.9 Cancellation & progress
- Every stage reports `StageFraction` 0..1:
  - ffmpeg: parse `out_time_us=` from `-progress pipe:1` ÷ duration.
  - yt-dlp: parse `[download]  42.3%` lines.
  - Whisper: Whisper.net progress handler (`WithProgressHandler`) or processed-seconds ÷ total.
  - Acoustics/vision: processed samples ÷ total.
  - LLM: windows done ÷ total.
- Cancel → kill process tree, dispose `WhisperProcessor`, mark stage `Pending` (not `Failed`), delete `*.tmp`. Cli exits 130.
- App shutdown during a job → cancel and wait ≤ 5 s.

---
