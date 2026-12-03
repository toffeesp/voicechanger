# Voice Changer

A native Windows desktop app that records your voice through the microphone, then lets you
play it back while shaping **pitch**, **resonance**, and **volume** in real time — plus a
live-monitor mode that lets you hear the effects on your voice as you speak.

Built with **C# / WPF (.NET 10)** and **NAudio**.

## Features

Since 1.1 the app is set up as a **feminine-voice lab**: a way for trans women (or anyone
doing MTF voice work) to hear a realistic feminised version of their own voice, measure
their pitch, and compare before/after.

- 🎤 Record from the default microphone (44.1 kHz, mono), or **open a WAV/MP3** file.
- ▶️ **Play with effects** / **Play original** — instant A/B of the same recording.
- 👩 **Voice presets** — Androgynous (≈165 Hz), Feminine (≈200 Hz), Soft & breathy
  (≈195 Hz), Bright (≈225 Hz). The app **measures your speaking pitch** (from the
  recording, or live from the mic) and computes the exact shift needed to land on the
  target, so a 90 Hz voice and a 130 Hz voice both end up at the same place.
- 🎚️ **Pitch** (−12 → +16 semitones) — PSOLA pitch shifting, which keeps the formants
  where they are (no chipmunk effect) and leaves consonants untouched. Readout shows
  `you 89 Hz → 200 Hz (feminine range)`.
- 🎚️ **Resonance** (×0.50 → ×1.80) — vocal-tract size, independent of pitch. Female
  formants sit roughly 15–20 % above male ones, so ×1.12–1.20 is the realistic range.
- 🌬️ **Breathiness** (0 → 100 %) — softer upper harmonics plus envelope-shaped
  aspiration noise, a key difference between typical feminine and masculine voice quality.
- 🎵 **Intonation** (×1.00 → ×1.80) — widens your pitch melody around your own average.
  A transposed voice keeps the flatter melody of the original; this restores the livelier
  movement of typical feminine speech.
- 📈 **Pitch analysis** — contour graph of the original (grey) and processed (pink) voice
  over masculine / androgynous / feminine bands, with median, range, melody width and
  "% of speech in the feminine range". During Monitor it scrolls live (input and output).
- 🎛️ **Monitor** — hear the effects on your voice live (headphones recommended).
- 💾 Save the original recording, or ⇪ **export the processed voice** as a WAV.
- 🔊 **Volume** (0 → 100%) — perceptual master output gain.
- 🖥️ Built-in Windows installer (per-user, no admin rights needed).

## How it works

The chain is **resonance → pitch (PSOLA, with intonation) → breathiness → limiter**
(`Audio/VoiceChain.cs`). The order is deliberate: the resonance warp is most accurate on
the original low voice, PSOLA then raises the pitch while carrying that envelope along,
and breath noise is added last so PSOLA's grain repetition cannot turn it into a buzz.

- `FormantShiftProvider` moves the vocal-tract resonances (formants) by spectral-envelope
  warping: each STFT frame's smooth envelope is separated from the harmonics with a
  real-cepstrum lifter, its frequency axis is rescaled by the resonance factor, and the
  ratio is applied as a smooth real gain with the original phase (no phase-vocoder
  artefacts). Bit-transparent at ×1.0.
  - The lifter adapts to the speaker's pitch (0.8 × the pitch period, now up to 12.5 ms so
    it also resolves voices below ~145 Hz; the old 5.5 ms cap blurred F1 into F2).
    Detections are median-filtered and held through unvoiced sounds, so it never flickers.
  - Gains are smoothed over ~40 ms and loudness is matched over ~250 ms (held in pauses),
    so the slider changes timbre, not volume.
- `PsolaPitchShifter` is a TD-PSOLA pitch shifter. It finds the glottal pulses (pitch
  marks: strongest pulse at a voicing onset, then cross-correlation from cycle to cycle),
  cuts two-period Hann grains around them, and lays them back closer together (higher
  pitch) or further apart (lower). Each grain keeps the vocal-tract response of its
  original pulse, so formants stay put without any correction. Unvoiced sounds (s, sh, f,
  t, k) are copied through unchanged, so fricatives keep their colour and plosives are not
  smeared. Voicing uses YIN with hysteresis, so a single missed frame mid-vowel cannot
  blip back to the original pitch. Intonation is built in: each voiced grain's pitch is
  compared with the running median and the deviation is scaled. Transparent at 0 st.
- `BreathProvider` (512-point STFT, after PSOLA) tilts the harmonics above ~1–3 kHz down
  (up to ≈ −5 dB) and adds random-phase noise shaped by the frame's spectral envelope,
  gated to speech. Calibrated so the 3–7 kHz harmonic-to-noise ratio is ≈17 dB at 25 %,
  ≈10 dB at 50 % and ≈1 dB at 100 %. Transparent at 0 %.
- `PeakLimiterSampleProvider` is a 2.9 ms look-ahead limiter with a −1 dBFS ceiling. It
  changes gain smoothly instead of reshaping the waveform (the old tanh clipper produced
  −15.5 dB of distortion on overdriven material; the limiter measures −121 dB) and is
  bit-exact below the ceiling.
- `StftSampleProvider` is the shared STFT plumbing (Hann/Hann, 4× overlap, latency
  pre-pad, end-of-stream flush so the last milliseconds are not cut off).
- `PitchTracker` is a streaming YIN F0 tracker (decimated to ~11 kHz). It drives PSOLA's
  voicing, the analysis graph, the live readouts and preset calibration. Accurate to
  0.1 Hz on synthetic voices from 85 to 350 Hz.
- `LiveMicProvider` is an adaptive jitter buffer for the live monitor: it pre-fills
  30 ms, bridges late microphone packets with a smooth decay and fade-in instead of
  dropping to silence, and trims surplus latency with a 2 ms crossfade.
- `VoiceChain` wires the stages together and renders offline for export and for the
  "with effects" analysis, which measures what the listener actually hears.
- Master volume is `NAudio`'s `VolumeSampleProvider` at the end of both chains.

### Measured against the 1.1 engine (WSOLA + resampling + formant compensation)

Real speech sample (89 Hz male speaker), same settings:

| Probe | 1.1 | 1.2 |
|-------|-----|-----|
| Plosive bursts smeared > 4 ms away at +14 st | 94 % | 0 % |
| Periodicity ("buzz") in s/sh noise at +14 st (input 0.38) | 0.43 | 0.32 |
| Fricative brightness at +8 / +14 st (input 4.35 kHz, ×1.15) | 5.13 / 4.21 kHz | 4.83 / 4.85 kHz |
| Voice roughness (YIN aperiodicity) at +8 / +14 st | 0.157 / 0.129 | 0.155 / 0.127 |
| Pitch error vs. target at +14 st | 0.19 st | 0.06 st |
| Formants of a 100 Hz vowel at +12 st ×1.16 (ideal 804/1396/3006 Hz)* | 784/1240/2996 | 800/1379/2987 |
| Limiter distortion when overdriven | −15.5 dB | −121 dB |
| Offline render speed | 12–14× real time | 37× real time |

\* 1.1 engine with the corrected formant stage; measured with the stage running after the shift.

## Build & run

Requirements: **.NET 10 SDK** (Windows).

```powershell
cd VoiceChanger
dotnet run
```

## Create the installer

The self-contained publish (no .NET runtime required on the target machine) and the
installer are produced like this:

```powershell
cd VoiceChanger

# 1. Publish self-contained (x64) without debug symbols
#    (PDBs and CodeView records embed absolute paths with your user name)
Remove-Item publish\win-x64 -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish -c Release -r win-x64 --self-contained true -p:DebugType=none -o publish\win-x64

# 2. Compile the Inno Setup installer
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" VoiceChanger.iss
```

The installer is written to `installer\VoiceChanger-Setup-1.2.0.exe`. It installs
per-user to `%LOCALAPPDATA%\Programs\Voice Changer`, creates Start Menu / desktop
shortcuts, and registers a proper uninstaller. Setup shows the GPL-3.0 license
(including its no-warranty and no-liability sections) and will not install until
you accept it.

Setup also checks the version recorded by a previous installation. An older
version is upgraded in place; if the same version (or a newer one) is already
installed, Setup explains that and exits without writing anything.

## Controls

| Control   | Range           | Default | Effect                                        |
|-----------|-----------------|---------|-----------------------------------------------|
| Pitch       | −12 … +16 st (0.1 st steps) | 0.0 st | shifts the note of the voice (formant-safe) |
| Resonance   | ×0.50 … ×1.80   | ×1.00   | moves vocal formants (timbre / resonance)     |
| Breathiness | 0 … 100 %       | 0 %     | softer, airier voice quality                  |
| Intonation  | ×1.00 … ×1.80   | ×1.00   | widens the pitch melody                       |
| Volume      | 0 … 100 %       | 100 %   | master output level                           |
| Monitor     | on / off        | off     | hear effects live while you speak             |

### Preset targets

| Preset | Target pitch | Resonance | Breathiness | Intonation |
|--------|--------------|-----------|-------------|------------|
| Androgynous    | 165 Hz | ×1.08 | 10 % | ×1.10 |
| Feminine       | 200 Hz | ×1.16 | 25 % | ×1.25 |
| Soft & breathy | 195 Hz | ×1.14 | 45 % | ×1.20 |
| Bright         | 225 Hz | ×1.22 | 20 % | ×1.35 |

The graph's bands (≈145 Hz and ≈175 Hz) are common voice-training reference points, not
hard rules — perceived gender also depends on resonance, melody and voice quality.

### Suggested workflow

1. Record 15–30 s of normal speech (or open a file). The app measures your pitch.
2. Click **Feminine**, then **Play with effects** / **Play original** to A/B.
3. Fine-tune: resonance first (it often matters as much as pitch), then breathiness and
   intonation. The analysis updates automatically after each change.
4. **Export with effects** to keep a target clip to practise against.

Each effect row also shows its frequency mapping in Hz: the pitch row a typical speaking
band (85–255 Hz) before → after, the resonance row the formant band (300–3500 Hz) before →
after. They update live as you drag.

## Notes

- PSOLA needs to look about one pitch period plus a pitch-analysis window ahead, so the
  live monitor's processing delay is ≈ 110–130 ms before the sound card's own buffers
  (more than the 1.1 engine's). Recorded playback and export are unaffected.
  Use headphones and, if the delay is distracting, judge the voice from recordings.
- If your default microphone isn't the one you want, select it in **Windows Settings →
  Sound** before starting.
- Both recording and monitoring share one microphone capture; you can record *and* monitor
  at the same time, and the recording always saves your raw (unprocessed) voice.

## License

Voice Changer is free software: you can redistribute it and/or modify it under
the terms of the GNU General Public License as published by the Free Software
Foundation, either version 3 of the License, or (at your option) any later
version.

It is distributed in the hope that it will be useful, but **WITHOUT ANY
WARRANTY**; without even the implied warranty of MERCHANTABILITY or FITNESS FOR
A PARTICULAR PURPOSE. To the extent permitted by applicable law, the copyright
holders and authors accept **no liability** for any damages arising from the use
of, or inability to use, this program.

See [`LICENSE.txt`](LICENSE.txt) for the full text. The installer shows this
notice and requires you to accept it before installing.
