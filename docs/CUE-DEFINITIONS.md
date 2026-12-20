# Behavioral & Linguistic Cue Definitions

> **Disclaimer:** `veritas-cue` is a **behavioral and linguistic cue analyzer**, not a lie detector. Every indicator below reflects vocal stress, hesitation, cognitive load, or textual inconsistency — **never proof of deception**.

## Acoustic Cues

| Category | What it measures | What it does NOT mean |
|----------|------------------|-----------------------|
| `VocalPitch` | Sustained F0 shift relative to the speaker's baseline (robust z-score ≥ 3.0). | Does not prove deceit; excitement, anger, pain, or emphasis also raise pitch. |
| `VocalEnergy` | RMS loudness shift relative to baseline (robust z-score ≥ 3.0). | Does not prove deceit; microphone distance or emotional emphasis affects volume. |
| `Pause` | Unusually long silence inside speech (`≥ max(0.7s, 1.5 × baseline P95)` and ≤ 5s). | Does not prove deceit; memory retrieval, careful phrasing, or fatigue cause pauses. |
| `SpeechRate` | Syllables/second shift in a 5s window relative to baseline (robust z-score ≥ 2.5). | Does not prove deceit; complex topics or nervousness change speaking pace. |

## Visual Cues (Optional)

| Category | What it measures | What it does NOT mean |
|----------|------------------|-----------------------|
| `Blink` | Blink-rate change per 10s window relative to baseline (robust z-score ≥ 2.5). | At 10 fps very short blinks are missed; dry eyes, lighting, or stress alter blink rate. |
| `Gaze` | Approximate gaze shift from head pose + eye-ROI pupil centroid (> 15°). | Approximate only; thinking, reading notes, or looking at an interviewer shifts gaze. |
| `HeadMovement` | Head-pose motion variance relative to baseline (robust z-score ≥ 3.0). | Does not prove deceit; gestures, posture adjustments, and emphasis move the head. |

## Linguistic Cues

| Category | What it measures | What it does NOT mean |
|----------|------------------|-----------------------|
| `Hedging` | Stacked qualifiers reducing commitment to a factual claim about the speaker's own actions or knowledge. | Polite speech, genuine uncertainty, or careful accuracy also uses qualifiers. |
| `Evasive` | Non-answer or answering a different question when a direct question is visible. | Legal constraints, privacy, or misunderstanding the question can cause non-answers. |
| `Deflection` | Abrupt topic switch, counter-question, or attacking the questioner after a specific question. | Frustration or rhetorical style can look like deflection. |
| `PronounShift` | Shift within one narrative from 1st-person singular to distancing forms (excluding normal Bulgarian pro-drop). | Generalizing an experience or speaking for a team legitimately shifts pronouns. |
| `TenseShift` | Unexplained shift in a past-event account to present tense or Bulgarian renarrative mood about own actions. | Storytelling style (historical present) is common and normal. |
| `Contradiction` | Two factual claims by the same speaker in the same recording that cannot both be true. | Misremembering, slips of the tongue, or ASR errors can create apparent contradictions. |
