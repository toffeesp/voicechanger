using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoiceChanger.Audio;

namespace VoiceChanger;

public partial class MainWindow : Window
{
    private const int SampleRate = 44100;

    // ----- shared microphone capture -----
    private WaveInEvent? _waveIn;
    private PitchTracker? _micTracker;
    private bool _recording;

    // ----- playback -----
    private WaveOutEvent? _waveOut;
    private FloatBufferSampleProvider? _source;
    private VoiceChain? _chain;
    private VolumeSampleProvider? _playbackVolume;

    // ----- live monitor -----
    private WaveOutEvent? _monitorOut;
    private LiveMicProvider? _liveMic;
    private VoiceChain? _monitorChain;
    private VolumeSampleProvider? _monitorVolume;
    private bool _monitoring;

    private readonly List<float> _recorded = new List<float>();
    private float _volumeGain = 1.0f;

    private readonly DispatcherTimer _timer;
    private volatile float _level;

    // ----- pitch analysis -----
    private const int LiveHistoryFrames = 6000;   // ~70 s
    private readonly List<float> _liveIn = new List<float>();
    private readonly List<float> _liveOut = new List<float>();
    private float[]? _recInContour;
    private float[]? _recOutContour;
    private double _hopSeconds = 0.0116;
    private PitchStats _recInStats;
    private readonly DispatcherTimer _analysisTimer;
    private CancellationTokenSource? _analysisCts;
    private int _tick;

    // Speaking pitch the presets are calibrated against.
    private double? _baselineHz;
    private string _baselineSource = "";
    private bool _baselineFromRecording;

    // ----- Hz readout reference bands -----
    private const double VoiceLowHz = 85.0;
    private const double VoiceHighHz = 255.0;
    private const double FormantLowHz = 300.0;
    private const double FormantHighHz = 3500.0;
    private const double AssumedBaselineHz = 115.0;

    private sealed record Preset(string Name, double TargetHz, float Resonance, float Breath, float Intonation);

    // Targets follow common voice-training figures: average adult female speaking
    // F0 is roughly 180-230 Hz, and female formants sit ~15-20 % above male ones.
    private static readonly Dictionary<string, Preset> Presets = new()
    {
        ["androgynous"] = new Preset("Androgynous", 165, 1.08f, 0.10f, 1.10f),
        ["feminine"] = new Preset("Feminine", 200, 1.16f, 0.25f, 1.25f),
        ["soft"] = new Preset("Soft & breathy", 195, 1.14f, 0.45f, 1.20f),
        ["bright"] = new Preset("Bright", 225, 1.22f, 0.20f, 1.35f),
    };

    public MainWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _timer.Tick += OnTimerTick;
        _analysisTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _analysisTimer.Tick += (_, _) => { _analysisTimer.Stop(); RunProcessedAnalysis(); };
        UpdateUi();
        UpdateFrequencyReadout();
        UpdateBaselineText();

        // "Open with…" / command line: load the given audio file.
        string[] args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && System.IO.File.Exists(args[1]))
            Loaded += (_, _) => LoadFile(args[1]);
    }

    // =======================================================================
    // Settings
    // =======================================================================

    private VoiceSettings CurrentSettings() => new VoiceSettings(
        (float)PitchSlider.Value,
        (float)(ResonanceSlider.Value / 100.0),
        (float)(BreathSlider.Value / 100.0),
        (float)(IntonationSlider.Value / 100.0));

    private void ApplySettings()
    {
        if (PitchSlider == null || ResonanceSlider == null || BreathSlider == null || IntonationSlider == null)
            return; // can fire during InitializeComponent
        var s = CurrentSettings();
        _chain?.Apply(s);
        _monitorChain?.Apply(s);
        UpdateFrequencyReadout();
        ScheduleProcessedAnalysis();
    }

    // =======================================================================
    // Microphone lifecycle (shared by recording and monitoring)
    // =======================================================================

    private void StartMic()
    {
        if (_waveIn != null) return;
        _micTracker = new PitchTracker(SampleRate);
        _waveIn = new WaveInEvent
        {
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            // Smaller, more frequent buffers keep the monitor's jitter buffer
            // evenly fed (fewer underruns, less latency).
            BufferMilliseconds = 20,
            NumberOfBuffers = 6,
        };
        _waveIn.DataAvailable += OnDataAvailable;
        _waveIn.StartRecording();
    }

    private void StopMic()
    {
        if (_waveIn == null) return;
        try { _waveIn.StopRecording(); } catch { /* ignore */ }
        _waveIn.Dispose();
        _waveIn = null;
        _micTracker = null;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        int samples = e.BytesRecorded / 2;
        var floats = new float[samples];
        float peak = 0f;

        for (int i = 0; i < samples; i++)
        {
            short v = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
            float f = v / 32768f;
            floats[i] = f;
            float a = f < 0 ? -f : f;
            if (a > peak) peak = a;
        }

        if (_recording)
        {
            lock (_recorded) _recorded.AddRange(floats);
        }
        if (_monitoring && _liveMic != null)
        {
            _liveMic.Write(floats, 0, samples);
        }
        _micTracker?.Process(floats, (hz, conf) => AddLive(_liveIn, conf >= 0.5f ? hz : 0f));
        _level = peak;
    }

    private static void AddLive(List<float> list, float hz)
    {
        lock (list)
        {
            list.Add(hz);
            if (list.Count > LiveHistoryFrames) list.RemoveRange(0, list.Count - LiveHistoryFrames + 1000);
        }
    }

    private static float[] Tail(List<float> list, int frames)
    {
        lock (list)
        {
            int n = Math.Min(frames, list.Count);
            return list.GetRange(list.Count - n, n).ToArray();
        }
    }

    private void ClearLive()
    {
        lock (_liveIn) _liveIn.Clear();
        lock (_liveOut) _liveOut.Clear();
    }

    // =======================================================================
    // Recording
    // =======================================================================

    private void StartRecording()
    {
        try
        {
            lock (_recorded) _recorded.Clear();
            _source = null;
            _recInContour = null;
            _recOutContour = null;
            _analysisCts?.Cancel();
            AnalysisInText.Text = "";
            AnalysisOutText.Text = "";
            if (!_monitoring) ClearLive();

            StartMic();
            _recording = true;
            _timer.Start();
            UpdateUi();
            Status("Recording… read a few sentences in your normal voice.");
        }
        catch (Exception ex)
        {
            Status("Could not start recording: " + ex.Message);
            StopRecording();
        }
    }

    private void StopRecording()
    {
        _recording = false;
        if (!_monitoring) StopMic();
        _level = 0;
        UpdateUi();

        int count;
        lock (_recorded) count = _recorded.Count;
        if (count > 0)
        {
            Status($"Recorded {count / (float)SampleRate:0.0} s — pick a preset or move the sliders, then press Play.");
            AnalyseRecording();
        }
        else
        {
            Status("Nothing was recorded.");
        }
    }

    // =======================================================================
    // Analysis of the recording
    // =======================================================================

    private float[] RecordedCopy()
    {
        lock (_recorded) return _recorded.ToArray();
    }

    private void AnalyseRecording()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0) return;

        _recInContour = PitchTracker.Analyse(data, SampleRate, out _hopSeconds);
        _recInStats = PitchStats.From(_recInContour);
        _recOutContour = null;

        if (_recInStats.HasData)
        {
            SetBaseline(_recInStats.MedianHz, "from your recording", fromRecording: true);
            AnalysisInText.Text =
                $"Original:  median {_recInStats.MedianHz:0} Hz  ·  range {_recInStats.LowHz:0}–{_recInStats.HighHz:0} Hz  ·  " +
                $"melody {_recInStats.SpreadSemitones:0.0} st  ·  {PitchStats.Zone(_recInStats.MedianHz)}";
        }
        else
        {
            AnalysisInText.Text = "Original:  not enough voiced speech to measure pitch — try speaking a bit longer or louder.";
        }

        RefreshGraph();
        RunProcessedAnalysis();
    }

    private void ScheduleProcessedAnalysis()
    {
        if (_recInContour == null || _recording) return;
        _analysisTimer.Stop();
        _analysisTimer.Start();
    }

    /// <summary>
    /// Renders the recording through the current settings in the background and
    /// measures the result, so the graph shows what the listener actually hears.
    /// </summary>
    private void RunProcessedAnalysis()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0 || _recInContour == null) return;

        _analysisCts?.Cancel();
        var cts = new CancellationTokenSource();
        _analysisCts = cts;
        var settings = CurrentSettings();
        AnalysisOutText.Text = "With effects:  analysing…";

        Task.Run(() =>
        {
            var rendered = VoiceChain.Render(data, SampleRate, settings, cts.Token);
            var contour = PitchTracker.Analyse(rendered, SampleRate, out _);
            return contour;
        }, cts.Token).ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsCanceled) return;
            if (t.IsFaulted)
            {
                AnalysisOutText.Text = "With effects:  analysis failed — " + t.Exception?.GetBaseException().Message;
                return;
            }
            _recOutContour = t.Result;
            var st = PitchStats.From(_recOutContour);
            AnalysisOutText.Text = st.HasData
                ? $"With effects:  median {st.MedianHz:0} Hz  ·  range {st.LowHz:0}–{st.HighHz:0} Hz  ·  melody {st.SpreadSemitones:0.0} st  ·  " +
                  $"{st.FeminineShare:P0} of speech in the feminine range"
                : "With effects:  no voiced speech detected.";
            RefreshGraph();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // =======================================================================
    // Playback
    // =======================================================================

    private void StartPlayback(bool original)
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing recorded yet. Click Record first.");
            return;
        }

        _source = new FloatBufferSampleProvider(data, SampleRate);
        ISampleProvider chainOut;
        if (original)
        {
            _chain = null;
            chainOut = _source;
        }
        else
        {
            _chain = new VoiceChain(_source, CurrentSettings());
            chainOut = _chain.Output;
        }
        _playbackVolume = new VolumeSampleProvider(chainOut) { Volume = _volumeGain };

        try
        {
            _waveOut = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
            _waveOut.PlaybackStopped += OnPlaybackStopped;
            _waveOut.Init(new SampleToWaveProvider16(_playbackVolume));
            _waveOut.Play();

            _timer.Start();
            UpdateUi();
            Status(original
                ? "Playing the original recording…"
                : "Playing with effects… move the sliders to change the voice live.");
        }
        catch (Exception ex)
        {
            _waveOut?.Dispose();
            ClearPlayback();
            Status("Could not start playback: " + ex.Message);
        }
    }

    private void ClearPlayback()
    {
        _waveOut = null;
        _source = null;
        _chain = null;
        _playbackVolume = null;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (sender != _waveOut) return; // a newer playback replaced this one
            _waveOut?.Dispose();
            ClearPlayback();
            if (!_recording && !_monitoring) _timer.Stop();
            UpdateUi();
            RefreshGraph();
            Status("Playback finished. Try another preset, or A/B with “Play original”.");
        });
    }

    private void StopPlayback()
    {
        if (_waveOut != null)
        {
            var w = _waveOut;
            ClearPlayback();
            try { w.Stop(); } catch { /* ignore */ }
            w.Dispose();
        }
        if (!_recording && !_monitoring) _timer.Stop();
        UpdateUi();
        RefreshGraph();
        Status("Stopped.");
    }

    // =======================================================================
    // Live monitor
    // =======================================================================

    private void StartMonitor()
    {
        if (_monitoring) return;
        try
        {
            if (!_recording) ClearLive();
            StartMic();

            _liveMic = new LiveMicProvider(SampleRate, 8192);
            _monitorChain = new VoiceChain(_liveMic, CurrentSettings());
            var tap = new PitchTapProvider(_monitorChain.Output,
                (hz, conf) => AddLive(_liveOut, conf >= 0.5f ? hz : 0f));
            _monitorVolume = new VolumeSampleProvider(tap) { Volume = _volumeGain };

            _monitorOut = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 3 };
            _monitorOut.Init(new SampleToWaveProvider16(_monitorVolume));
            _monitorOut.Play();

            _monitoring = true;
            _timer.Start();
            UpdateUi();
            Status("Monitoring live — you hear your voice through the effects. Headphones recommended.");
        }
        catch (Exception ex)
        {
            StopMonitor();
            Status("Could not start monitoring: " + ex.Message);
        }
    }

    private void StopMonitor()
    {
        if (_monitorOut != null)
        {
            try { _monitorOut.Stop(); } catch { /* ignore */ }
            _monitorOut.Dispose();
            _monitorOut = null;
        }
        _liveMic = null;
        _monitorChain = null;
        _monitorVolume = null;
        _monitoring = false;

        if (!_recording) StopMic();
        if (!_recording && _waveOut == null) _timer.Stop();
        if (MonitorToggle.IsChecked == true) MonitorToggle.IsChecked = false;
        UpdateUi();
        RefreshGraph();
        Status("Monitoring stopped.");
    }

    private void MonitorToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (MonitorToggle.IsChecked == true) StartMonitor();
        else StopMonitor();
    }

    // =======================================================================
    // Files
    // =======================================================================

    private void SaveWav()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing to save yet.");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "WAV audio (*.wav)|*.wav",
            FileName = "recording.wav",
        };
        if (dlg.ShowDialog() == true)
        {
            WriteWav(dlg.FileName, data);
            Status("Saved " + dlg.FileName);
        }
    }

    private static void WriteWav(string path, float[] data)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(SampleRate, 16, 1));
        foreach (float f in data)
            writer.WriteSample(Math.Clamp(f, -1f, 1f));
    }

    private async void ExportProcessed()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing to export yet.");
            return;
        }

        var s = CurrentSettings();
        var dlg = new SaveFileDialog
        {
            Filter = "WAV audio (*.wav)|*.wav",
            FileName = $"voice {s.Semitones:+0.0;-0.0;0.0}st res{s.Resonance:0.00} breath{s.Breathiness * 100:0} inton{s.Intonation:0.00}.wav",
        };
        if (dlg.ShowDialog() != true) return;

        ExportButton.IsEnabled = false;
        Status("Exporting…");
        try
        {
            string path = dlg.FileName;
            await Task.Run(() => WriteWav(path, VoiceChain.Render(data, SampleRate, s)));
            Status("Exported " + path);
        }
        catch (Exception ex)
        {
            Status("Export failed: " + ex.Message);
        }
        finally
        {
            UpdateUi();
        }
    }

    private void OpenWav()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Audio files (*.wav;*.mp3;*.aiff)|*.wav;*.mp3;*.aiff;*.aif|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        LoadFile(dlg.FileName);
    }

    private void LoadFile(string path)
    {
        try
        {
            float[] data = LoadMono(path);
            if (_waveOut != null) StopPlayback();
            lock (_recorded)
            {
                _recorded.Clear();
                _recorded.AddRange(data);
            }
            UpdateUi();
            Status($"Loaded {System.IO.Path.GetFileName(path)} ({data.Length / (float)SampleRate:0.0} s).");
            AnalyseRecording();
        }
        catch (Exception ex)
        {
            Status("Could not open the file: " + ex.Message);
        }
    }

    /// <summary>Reads any NAudio-supported file as mono 44.1 kHz floats.</summary>
    private static float[] LoadMono(string path)
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider p = reader;
        if (p.WaveFormat.Channels == 2) p = new StereoToMonoSampleProvider(p) { LeftVolume = 0.5f, RightVolume = 0.5f };
        else if (p.WaveFormat.Channels > 2) throw new NotSupportedException("Only mono or stereo files are supported.");
        if (p.WaveFormat.SampleRate != SampleRate) p = new WdlResamplingSampleProvider(p, SampleRate);

        var list = new List<float>();
        var buf = new float[SampleRate];
        int n;
        while ((n = p.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i++) list.Add(buf[i]);
            if (list.Count > SampleRate * 600) throw new NotSupportedException("Files longer than 10 minutes are not supported.");
        }
        return list.ToArray();
    }

    // =======================================================================
    // Presets & baseline
    // =======================================================================

    private void SetBaseline(double hz, string source, bool fromRecording)
    {
        _baselineHz = hz;
        _baselineSource = source;
        _baselineFromRecording = fromRecording;
        UpdateBaselineText();
        UpdateFrequencyReadout();
    }

    private void UpdateBaselineText()
    {
        if (BaselineText == null) return;
        BaselineText.Text = _baselineHz is double b
            ? $"Your speaking pitch: {b:0} Hz ({_baselineSource}) — {PitchStats.Zone(b)}"
            : "Your speaking pitch: not measured yet";
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;

        if (key == "natural")
        {
            PitchSlider.Value = 0;
            ResonanceSlider.Value = 100;
            BreathSlider.Value = 0;
            IntonationSlider.Value = 100;
            Status("Natural — all effects off.");
            return;
        }

        var p = Presets[key];
        double baseline = _baselineHz ?? AssumedBaselineHz;
        double st = 12.0 * Math.Log2(p.TargetHz / baseline);
        st = Math.Clamp(Math.Round(st, 1), PitchSlider.Minimum, PitchSlider.Maximum);

        PitchSlider.Value = st;
        ResonanceSlider.Value = Math.Round(p.Resonance * 100);
        BreathSlider.Value = Math.Round(p.Breath * 100);
        IntonationSlider.Value = Math.Round(p.Intonation * 100);

        string reached = $"{baseline * Math.Pow(2, st / 12.0):0} Hz";
        Status(_baselineHz.HasValue
            ? $"{p.Name}: {baseline:0} Hz → {reached} ({st:+0.0;-0.0} st). Fine-tune with the sliders."
            : $"{p.Name}: assuming a {AssumedBaselineHz:0} Hz voice ({st:+0.0;-0.0} st). Record a few sentences so the app can measure your pitch and get it right.");
    }

    // =======================================================================
    // Sliders (update all active effect chains)
    // =======================================================================

    private void PitchSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PitchText == null) return; // can fire during InitializeComponent
        PitchText.Text = $"{e.NewValue:+0.0;-0.0;0.0} st";
        ApplySettings();
    }

    private void ResonanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ResonanceText == null) return;
        ResonanceText.Text = "×" + (e.NewValue / 100.0).ToString("0.00");
        ApplySettings();
    }

    private void BreathSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BreathText == null) return;
        BreathText.Text = $"{e.NewValue:0}%";
        ApplySettings();
    }

    private void IntonationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IntonationText == null) return;
        IntonationText.Text = "×" + (e.NewValue / 100.0).ToString("0.00");
        ApplySettings();
    }

    /// <summary>
    /// Recomputes the Hz readouts under the pitch and resonance sliders.
    ///
    /// Pitch: the measured speaking pitch (or a typical 85–255 Hz band when not
    /// measured yet) mapped through the shift ratio.
    /// Resonance: the formant band mapped through the resonance scale (the PSOLA
    /// pitch stage leaves formants in place, so the slider value is what you hear).
    /// </summary>
    private void UpdateFrequencyReadout()
    {
        if (PitchHzText == null || ResonanceHzText == null ||
            PitchSlider == null || ResonanceSlider == null) return;

        double pitchRatio = Math.Pow(2.0, PitchSlider.Value / 12.0);
        if (_baselineHz is double b)
        {
            double outHz = b * pitchRatio;
            PitchHzText.Text = $"you {b:0} Hz → {outHz:0} Hz  ({PitchStats.Zone(outHz)})";
        }
        else
        {
            PitchHzText.Text =
                $"{VoiceLowHz:0}–{VoiceHighHz:0} Hz → {VoiceLowHz * pitchRatio:0}–{VoiceHighHz * pitchRatio:0} Hz";
        }

        double net = ResonanceSlider.Value / 100.0;
        ResonanceHzText.Text =
            $"formants {FormantLowHz:0}–{FormantHighHz:0} Hz → {FormantLowHz * net:0}–{FormantHighHz * net:0} Hz";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText == null) return;
        int pct = (int)Math.Round(e.NewValue);
        VolumeText.Text = pct + "%";
        _volumeGain = (float)Math.Pow(pct / 100.0, 1.6); // perceptual curve
        if (_playbackVolume != null) _playbackVolume.Volume = _volumeGain;
        if (_monitorVolume != null) _monitorVolume.Volume = _volumeGain;
    }

    // =======================================================================
    // Buttons
    // =======================================================================

    private void RecordButton_Click(object sender, RoutedEventArgs e) => StartRecording();

    private void PlayButton_Click(object sender, RoutedEventArgs e) => StartPlayback(original: false);

    private void PlayOriginalButton_Click(object sender, RoutedEventArgs e) => StartPlayback(original: true);

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording) StopRecording();
        else StopPlayback();
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e) => OpenWav();

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveWav();

    private void ExportButton_Click(object sender, RoutedEventArgs e) => ExportProcessed();

    // =======================================================================
    // UI upkeep
    // =======================================================================

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _tick++;
        if (_recording)
        {
            int c;
            lock (_recorded) c = _recorded.Count;
            Meter.Value = _level;
            MeterText.Text = $"{c / (float)SampleRate:0.0}s";
            Status(_monitoring
                ? $"● Recording {c / (float)SampleRate:0.0} s   ·   monitoring live"
                : $"● Recording… {c / (float)SampleRate:0.0} s");
        }
        else if (_monitoring)
        {
            Meter.Value = _level;
            MeterText.Text = "mic";
        }
        else if (_waveOut != null && _source != null)
        {
            float total = _source.Length / (float)SampleRate;
            float pos = _source.Position / (float)SampleRate;
            Meter.Value = _source.Length > 0 ? (double)_source.Position / _source.Length : 0;
            MeterText.Text = $"{pos:0.0} / {total:0.0}s";
        }

        if (_recording || _monitoring) UpdateLiveAnalysis();
        RefreshGraph();
    }

    private void UpdateAnalysisVisibility()
    {
        bool live = _recording || _monitoring;
        LiveText.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        var summary = live ? Visibility.Collapsed : Visibility.Visible;
        AnalysisInText.Visibility = summary;
        AnalysisOutText.Visibility = summary;
        if (live && string.IsNullOrEmpty(LiveText.Text)) LiveText.Text = "Live:  speak to see your pitch…";
        if (!live) LiveText.Text = "";
    }

    /// <summary>Live readouts while the microphone is open.</summary>
    private void UpdateLiveAnalysis()
    {
        int recent = (int)(2.0 / _hopSeconds);
        var inStats = PitchStats.From(Tail(_liveIn, recent));
        var outStats = _monitoring ? PitchStats.From(Tail(_liveOut, recent)) : default;

        string now = inStats.HasData
            ? $"Live:  you {inStats.MedianHz:0} Hz ({PitchStats.Zone(inStats.MedianHz)})"
            : "Live:  speak to see your pitch…";
        if (outStats.HasData)
            now += $"   →   output {outStats.MedianHz:0} Hz ({PitchStats.Zone(outStats.MedianHz)})";
        if (_monitoring && !_recording) Status("● " + now);
        LiveText.Text = now;

        // Without a recording, calibrate the presets from the live voice
        // (median over the last ~10 s, refreshed about once a second).
        if (!_baselineFromRecording && _tick % 12 == 0)
        {
            var longStats = PitchStats.From(Tail(_liveIn, (int)(10.0 / _hopSeconds)));
            if (longStats.VoicedFrames >= 150)
                SetBaseline(longStats.MedianHz, "live mic", fromRecording: false);
        }
    }

    private void RefreshGraph()
    {
        if (Graph == null) return;
        if (_recording || _monitoring)
        {
            int frames = (int)(6.0 / _hopSeconds);
            var input = Tail(_liveIn, frames);
            var output = _monitoring ? Tail(_liveOut, frames) : null;
            // Pad to the full window so the trace scrolls in from the right.
            Graph.SetData(PadLeft(input, frames), output == null ? null : PadLeft(output, frames));
        }
        else if (_recInContour != null)
        {
            double playhead = -1;
            if (_waveOut != null && _source != null && _source.Length > 0)
            {
                // The output device lags the read position by its buffer.
                double pos = _source.Position - SampleRate * 0.12;
                playhead = Math.Max(0, pos) / _source.Length;
            }
            Graph.SetData(_recInContour, _recOutContour, playhead);
        }
        else
        {
            Graph.SetData(null, null);
        }
    }

    private static float[] PadLeft(float[] a, int length)
    {
        if (a.Length >= length) return a;
        var r = new float[length];
        Array.Copy(a, 0, r, length - a.Length, a.Length);
        return r;
    }

    private void UpdateUi()
    {
        int count;
        lock (_recorded) count = _recorded.Count;

        bool playing = _waveOut != null;
        bool has = count > 0;
        RecordButton.IsEnabled = !_recording && !playing;
        PlayButton.IsEnabled = !_recording && !playing && has;
        PlayOriginalButton.IsEnabled = !_recording && !playing && has;
        StopButton.IsEnabled = _recording || playing;
        OpenButton.IsEnabled = !_recording;
        SaveButton.IsEnabled = !_recording && has;
        ExportButton.IsEnabled = !_recording && has;
        MonitorToggle.IsEnabled = true; // monitoring can be toggled at any time
        UpdateAnalysisVisibility();
    }

    private void Status(string text) => StatusText.Text = text;

    protected override void OnClosed(EventArgs e)
    {
        _timer?.Stop();
        _analysisTimer?.Stop();
        _analysisCts?.Cancel();
        if (_monitorOut != null) { try { _monitorOut.Stop(); } catch { /* ignore */ } _monitorOut.Dispose(); _monitorOut = null; }
        if (_waveOut != null) { try { _waveOut.Stop(); } catch { /* ignore */ } _waveOut.Dispose(); _waveOut = null; }
        if (_waveIn != null) { try { _waveIn.StopRecording(); } catch { /* ignore */ } _waveIn.Dispose(); _waveIn = null; }
        base.OnClosed(e);
    }
}
