# Voice Changer — Summary

A native Windows desktop app that records your voice through the microphone, then lets you
play it back while shaping **pitch**, **resonance**, and **volume** in real time — plus a
live-monitor mode that lets you hear the effects on your voice as you speak.

Built with **C# / WPF (.NET 10)** and **NAudio**.

## What was delivered

1. **Live monitor** (`Audio/LiveMicProvider.cs` + `MainWindow`)
   - A "Monitor" toggle switch streams the microphone through the same
     pitch/resonance/volume/limiter chain in real time, so you hear the effect on your
     voice while you speak.
   - A thread-safe producer/consumer ring buffer (`LiveMicProvider`) feeds the mic into the
     chain; it silence-pads so playback never treats a brief gap as end-of-stream.
   - Recording and monitoring share one mic capture and can run simultaneously; recording
     always saves the raw voice.

2. **Master volume** (uses NAudio's `VolumeSampleProvider`)
   - A 🔊 Volume slider (0–100%) with a perceptual gain curve, applied at the end of both
     the playback and monitor chains.

3. **Improved UI** — full dark-themed redesign:
   - Gradient accent (indigo → blue) header, card sections, rounded buttons (Record in red,
     Play in accent), custom filled sliders, a toggle-switch for monitor, a live
     level/progress meter, and a cleaner status line.

4. **Windows installer**
   - Self-contained x64 publish (no .NET runtime needed on the target machine).
   - Inno Setup script → per-user install, Start Menu + desktop shortcuts, uninstaller,
     custom app icon (generated `Assets\AppIcon.ico`).

## Verification

- Builds cleanly; app launches.
- Pitch and formant engines re-validated numerically against synthetic vowels and real speech:
  - The pitch and formant stages at 0 st / ×1.0 are transparent apart from the fixed
    768-sample analysis delay: the residual sits at the 16-bit quantisation floor
    (≈ −91 dBFS, 75 dB SNR). In the full chain the only further change is the soft limiter
    gently squashing the few peaks above 85 % of full scale (residual ≈ −57 dBFS).
  - Formants track the slider: a 700/1200/2800 Hz vowel becomes ≈1050/1800/4200 Hz at
    ×1.5 and ≈560/960/2240 Hz at ×0.8, with pitch unchanged (F0 stays 120 Hz).
  - Works across the speech range (F0 ≈ 80–450 Hz). The pitch-adaptive lifter is
    median-filtered over seven frames and held through unvoiced sounds, so it cannot
    flicker frame to frame.
  - Real speech, 12 s, ×1.25: median level +0.2 dB, short-term (100 ms) level spread
    ±1.0 dB (95th percentile 2.6 dB, max 3.9 dB) — no pumping.
  - Pitch +7 st: level −17.1 dBFS vs −16.7 dBFS input (the old phase vocoder lost 4.4 dB).
    Formant compensation keeps the vocal tract at its original size: the real-speech
    envelope peaks stay at 1680/3316 Hz, whereas the uncompensated shift drags them to
    2412/4953 Hz.
  - The full chain renders ≈17× faster than real time in the offline harness (including
    WAV file I/O), so it runs comfortably in real time.
- Installer pipeline tested end-to-end: **silent install → installed app launches → silent
  uninstall removes cleanly**. The 1.0.5 setup is a rebuild with the same script and a fresh
  self-contained publish.

## What changed in 1.0.2

The resonance stage was rebuilt because it sounded artificial:

- **Root cause:** the cepstral lifter had a fixed 2.2 ms cutoff, which merged F1 and F2 into
  a single broad hump. Warping that hump produced a hollow EQ bump instead of moving
  formants, and its frame-to-frame jitter added a warble.
- **Fix:** pitch-adaptive lifter (≈0.8 × the detected pitch period), so harmonics are still
  removed but individual formants stay resolved. Plus a smoothed gain curve (~40 ms), a
  pause-gated loudness match (~250 ms), and unity gain initialisation to remove the startup
  fade-in.
- **Pitch compensation:** effective formant scale = slider ÷ pitch ratio, so changing pitch
  no longer drags the formants (chipmunk effect).
- **UI:** resonance range narrowed to ×0.50–×1.80 with a "deeper · natural · brighter" hint.

## What changed in 1.0.4 (sound-quality pass)

The pitch stage was the dominant source of the remaining "artificial" sound, and the
formant streamer had a latency bug:

- **Pitch shifter rewritten.** The old stage wrapped NAudio's `SmbPitchShifter`, a classic
  STFT phase vocoder. It was not transparent even at ×1.0 (accumulated synthesis phases
  decorrelated the harmonics, leaving a faint phasey sheen on every recording), it moved
  bins instead of interpolating them at non-integer ratios (metallic roughness), and it
  lost ≈4.8 dB of level at +7 st. It is now a WSOLA time-stretcher followed by a cubic
  resampler: short waveform segments are repeated/skipped with a similarity search, so the
  harmonic structure is never rebuilt from bins. At ×1.0 the analysis and synthesis hops
  are equal and the stage is transparent; at +7 st the level is preserved.
- **Splice search widened.** The similarity search now spans ±512 samples instead of ±256.
  At ±256 it could lock onto a half-pitch-period offset on some voices, which partially
  cancelled the formants (a 120 Hz test vowel lost its F1/F2 shape). ±512 spans a full
  pitch period for normal speech (down to ≈60–70 Hz); the same vowel now shifts
  700/1200/2800 → 1050/1800/4200 Hz as expected.
- **Formant streamer gap fixed.** The provider can only emit its first block after a full
  analysis frame has arrived (768 samples, 17.4 ms). It used to let the streamer pad that
  silence into the middle of playback (~75 ms in), which clicked. The constructor now
  pre-pads the output by the same amount, so the stream is a clean delayed copy.
- **Lifter stabilised.** The cepstral pitch peak is easily confused with the spectral
  envelope, so the cutoff used to flicker between ~1.5 ms and ~5.5 ms from frame to frame
  (audible as a faint warble). The search now starts above the envelope region (2.2 ms),
  requires a real local maximum, and uses the median of the last seven detections, holding
  the previous value through unvoiced frames and silence.

## What changed in 1.0.5

Frequency readouts under both effect sliders, so you can see what the settings do in Hz:

- **Pitch row:** `85–255 Hz → 127–382 Hz` at +7 st. The left side is a typical speaking
  fundamental (low male to high female); the right side is that band mapped through
  `2^(st/12)`.
- **Resonance row:** `formants 300–3500 Hz → 375–4375 Hz` at ×1.25. This shows the **net**
  envelope position the listener hears — the pitch stage drags formants by the pitch ratio
  and the formant stage cancels it again, so the readout uses `pitch ratio × effective
  scale` (including the stage's 0.45–3.0 clamp) rather than the raw slider value.
- Both readouts update live while dragging, use the same code path as `ApplyResonance`, and
  fit at the extremes (−12 st / ×1.80) without truncating the hint text.

## What changed in 1.1.0 (feminine-voice lab)

Repurposed as a tool for testing a realistic MTF / feminised voice:

- **Pitch tracking** (`Audio/PitchTracker.cs`, YIN): accurate to 0.1 Hz on synthetic
  voices 85–350 Hz; measures the sample speaker at 89 Hz median.
- **Calibrated presets**: Androgynous / Feminine / Soft & breathy / Bright. The shift is
  computed from the measured speaking pitch. On the sample (89 Hz) they reach 165 / 199 /
  194 / 223 Hz against targets of 165 / 200 / 195 / 225 Hz; level change ≤ 0.6 dB.
- **Pitch range widened to +16 st** — low voices need +12…+16 st to reach 200 Hz. The
  formant compensation clamp was lowered (0.45 → 0.30) so it still holds there. On a
  synthetic 100 Hz vowel, formants after +12 st ×1.16 land at 802/1390/2993 Hz vs
  804/1396/3006 Hz for an ideal female vowel (within ~1–2 % up to +14 st).
- **Breathiness**: high-band harmonic tilt + envelope-shaped aspiration noise, gated to
  speech; 3–7 kHz HNR ≈ 17 / 9 / 1 dB at 25 / 50 / 100 %.
- **Intonation**: widens the melody around the running median pitch (×1.3 → 1.22× wider,
  ×1.6 → 1.44× on real speech) without moving the median. The formant stage now
  compensates against the shifter's live ratio, so the melody does not wobble the timbre.
- **Pitch analysis card**: contour graph with masculine/androgynous/feminine bands,
  original vs processed (rendered offline in the background, so it shows what the
  listener hears), median, range, melody width and % in feminine range; live scrolling
  input/output contours while monitoring.
- **A/B and files**: Play original, Open WAV/MP3 (also via command line / "Open with"),
  Export with effects.
- Neutral settings remain transparent apart from the limiter (residual −56.7 dBFS).
- Full chain still renders 11–14× faster than real time.

## What changed in 1.2.0 (playback quality)

New engine, chosen and tuned with objective measurements on the real speech sample
(details and the before/after table are in README → "Measured against the 1.1 engine"):

- **TD-PSOLA pitch shifter** (`Audio/PsolaPitchShifter.cs`) replaces WSOLA + resampling +
  formant compensation. Plosives are no longer doubled/smeared (94 % → 0 % of burst energy
  displaced at +14 st), "s/sh" lose their buzz, fricative brightness no longer depends on
  the shift, pitch error drops 0.19 → 0.06 st. Pitch marks use cross-correlation only
  (peak-snapping was measured to add jitter); voicing has hysteresis (removed mid-vowel
  dropouts). Intonation moved inside PSOLA, so it is exactly aligned per grain.
- **Resonance before pitch.** The formant warp now runs on the original (low, harmonic-
  dense) voice, and its lifter cap was raised from 5.5 to 12.5 ms. At +12 st ×1.16 a test
  vowel's formants land at 800/1379/2987 Hz vs ideal 804/1396/3006 (was 784/1240/2996).
  An iterative "true envelope" estimator was tried and measured worse, so it was dropped.
- **Breathiness** moved to its own 512-point stage after PSOLA (so noise is not repeated
  into a buzz) and was recalibrated to the same HNR targets.
- **Look-ahead peak limiter** replaces the tanh clipper: −121 dB vs −15.5 dB distortion
  when overdriven, bit-exact below −1 dBFS.
- **End-of-stream flush** in all stages: renders/playback no longer lose the last ms.
- **Live monitor**: adaptive jitter buffer (smooth bridging of late mic packets, latency
  trimming with crossfade), steady PSOLA read-ahead, 20 ms mic buffers. Underruns in a
  jittery simulation dropped from 4 to 1 per 12 s. Trade-off: PSOLA needs more look-ahead,
  so monitor latency is higher (≈110–130 ms processing before device buffers).
- Each stage verified bit-transparent at neutral settings; renders 37× real time.
- **UI fits a 1080p screen without scrolling.** Both apps now open at 1280×1000 with
  tighter card spacing and a shorter pitch graph; the scroll viewer stays as a fallback
  for smaller windows.
- **Installer version checks.** Both installers compare against the installed version:
  an older one is upgraded in place, while the same or a newer version stops with a
  message and writes nothing.

## Key artifacts

| Item | Location |
|------|----------|
| Source / project | `VoiceChanger\` |
| Installer script | `VoiceChanger\VoiceChanger.iss` |
| Installer (ready to run) | `VoiceChanger\installer\VoiceChanger-Setup-1.2.0.exe` (51 MB) |
| Self-contained publish | `VoiceChanger\publish\win-x64\` |
| App icon | `VoiceChanger\Assets\AppIcon.ico` |
| Icon generator | `VoiceChanger\tools\make-icon.ps1` |

## Use it

Run the app for development:

```powershell
cd VoiceChanger
dotnet run
```

Rebuild the installer after any code change:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o publish\win-x64
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" VoiceChanger.iss
```

To try the installer now, double-click `VoiceChanger\installer\VoiceChanger-Setup-1.2.0.exe`.

## Caveat

The PSOLA pitch shifter looks about one pitch period plus a pitch-analysis window ahead,
so live monitoring adds ≈110–130 ms of processing delay on top of the sound card's buffers.
Recorded playback and export are not affected. All quality figures are objective
measurements; final judgement of how natural the voice sounds should be by ear.
