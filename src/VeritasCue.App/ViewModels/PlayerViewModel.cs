using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using VeritasCue.App.Converters;

namespace VeritasCue.App.ViewModels;

/// <summary>
/// Owns <see cref="LibVLC"/> and <see cref="MediaPlayer"/>; throttles <c>TimeChanged</c>
/// to 10 Hz on the UI dispatcher and implements paused frame-render seek (SPEC §3.5).
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _mediaPlayer;
    private readonly Dispatcher _dispatcher;
    private LibVLCSharp.Shared.Media? _currentMedia;
    private long _lastUiDispatchTicks;
    private volatile bool _pauseAfterSeekRender;
    private volatile bool _isEnded;
    private bool _disposed;
    private long _pendingSeekMs = -1;

    [ObservableProperty]
    private double _positionSec;

    [ObservableProperty]
    private double _durationSec;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _hasMedia;

    [ObservableProperty]
    private string _timeDisplay = "00:00.0 / 00:00.0";

    [ObservableProperty]
    private float _playbackRate = 1.0f;

    public bool IsHalfSpeed => Math.Abs(PlaybackRate - 0.5f) < 0.01f;
    public bool IsThreeQuarterSpeed => Math.Abs(PlaybackRate - 0.75f) < 0.01f;
    public bool IsNormalSpeed => Math.Abs(PlaybackRate - 1.0f) < 0.01f;

    partial void OnPlaybackRateChanged(float value)
    {
        OnPropertyChanged(nameof(IsHalfSpeed));
        OnPropertyChanged(nameof(IsThreeQuarterSpeed));
        OnPropertyChanged(nameof(IsNormalSpeed));
    }

    [RelayCommand]
    public void SetPlaybackRate(object? rateParameter)
    {
        float rate = rateParameter switch
        {
            float f => f,
            double d => (float)d,
            string s when float.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out float parsed) => parsed,
            _ => 1.0f,
        };

        rate = Math.Clamp(rate, 0.5f, 1.0f);
        PlaybackRate = rate;
        if (HasMedia)
        {
            _mediaPlayer.SetRate(rate);
        }
    }

    public event Action<double>? PositionUpdated;
    public event Action? PlayRequested;

    public PlayerViewModel()
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _libVlc = new LibVLC("--no-video-title-show", "--quiet");
        _mediaPlayer = new MediaPlayer(_libVlc);

        _mediaPlayer.TimeChanged += OnTimeChanged;
        _mediaPlayer.Playing += OnPlaying;
        _mediaPlayer.Paused += OnPaused;
        _mediaPlayer.Stopped += OnStopped;
        _mediaPlayer.EndReached += OnEndReached;
        _mediaPlayer.LengthChanged += OnLengthChanged;
    }

    public MediaPlayer MediaPlayer => _mediaPlayer;

    public void LoadMedia(string localPath, double? knownDurationSec = null)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            return;
        }

        _isEnded = false;
        _pauseAfterSeekRender = false;
        Interlocked.Exchange(ref _pendingSeekMs, -1);

        _mediaPlayer.Stop();
        _currentMedia?.Dispose();

        _currentMedia = new LibVLCSharp.Shared.Media(_libVlc, new Uri(Path.GetFullPath(localPath)));
        _mediaPlayer.Media = _currentMedia;
        HasMedia = true;
        PositionSec = 0.0;
        if (knownDurationSec is > 0)
        {
            DurationSec = knownDurationSec.Value;
        }

        UpdateTimeDisplay();
    }

    [RelayCommand]
    public void TogglePlayPause()
    {
        if (!HasMedia)
        {
            return;
        }

        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
            return;
        }

        _pauseAfterSeekRender = false;
        Interlocked.Exchange(ref _pendingSeekMs, -1);

        // LibVLC enters VLCState.Ended at EOF; Stop() is required before Play() will restart.
        if (_isEnded || _mediaPlayer.State == VLCState.Ended)
        {
            _isEnded = false;
            PositionSec = 0.0;
            UpdateTimeDisplay();
            PositionUpdated?.Invoke(0.0);
            _mediaPlayer.Stop();
        }

        PlayRequested?.Invoke();
        _mediaPlayer.Play();
    }

    public void SeekTo(TimeSpan position)
    {
        if (!HasMedia)
        {
            return;
        }

        long targetMs = Math.Max(0L, (long)position.TotalMilliseconds);
        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.Time = targetMs;
        }
        else
        {
            // LibVLC ignores Time assignments while Stopped/Ended; apply seek once Playing fires.
            if (_isEnded || _mediaPlayer.State == VLCState.Ended)
            {
                _isEnded = false;
                _mediaPlayer.Stop();
            }

            Interlocked.Exchange(ref _pendingSeekMs, targetMs);
            _pauseAfterSeekRender = true;
            _mediaPlayer.Play();
        }

        PositionSec = targetMs / 1000.0;
        UpdateTimeDisplay();
        PositionUpdated?.Invoke(PositionSec);
    }

    private void OnPlaying(object? sender, EventArgs e)
    {
        _isEnded = false;
        long seekMs = Interlocked.Exchange(ref _pendingSeekMs, -1);
        bool pauseAfter = _pauseAfterSeekRender;
        _pauseAfterSeekRender = false;

        if (seekMs >= 0 || pauseAfter || Math.Abs(PlaybackRate - 1.0f) > 0.01f)
        {
            float targetRate = PlaybackRate;
            // Never call LibVLC methods directly on its own event thread.
            Task.Run(async () =>
            {
                if (Math.Abs(targetRate - 1.0f) > 0.01f)
                {
                    _mediaPlayer.SetRate(targetRate);
                }

                if (seekMs >= 0)
                {
                    _mediaPlayer.Time = seekMs;
                }

                if (pauseAfter)
                {
                    await Task.Delay(80).ConfigureAwait(false);
                    _mediaPlayer.SetPause(true);
                }
            });
        }

        _dispatcher.BeginInvoke(() => IsPlaying = !pauseAfter);
    }

    private void OnPaused(object? sender, EventArgs e)
    {
        _dispatcher.BeginInvoke(() => IsPlaying = false);
    }

    private void OnStopped(object? sender, EventArgs e)
    {
        _isEnded = false;
        _dispatcher.BeginInvoke(() => IsPlaying = false);
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        // Never call Stop()/Play() from LibVLC's EndReached event thread (causes deadlock).
        _isEnded = true;
        _pauseAfterSeekRender = false;
        Interlocked.Exchange(ref _pendingSeekMs, -1);
        _dispatcher.BeginInvoke(() => IsPlaying = false);
    }

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        if (e.Length > 0)
        {
            double dur = e.Length / 1000.0;
            _dispatcher.BeginInvoke(() =>
            {
                DurationSec = dur;
                UpdateTimeDisplay();
            });
        }
    }

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastUiDispatchTicks) < 100)
        {
            return;
        }

        Interlocked.Exchange(ref _lastUiDispatchTicks, now);
        double sec = Math.Max(0.0, e.Time / 1000.0);

        _dispatcher.BeginInvoke(() =>
        {
            PositionSec = sec;
            UpdateTimeDisplay();
            PositionUpdated?.Invoke(sec);
        });
    }

    private void UpdateTimeDisplay()
    {
        TimeDisplay = $"{SecondsToTimestampConverter.Format(PositionSec)} / {SecondsToTimestampConverter.Format(DurationSec)}";
    }

    public void Dispose()
    {
        // Called by the closing window and again by the DI host; LibVLC crashes when used after release.
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mediaPlayer.TimeChanged -= OnTimeChanged;
        _mediaPlayer.Playing -= OnPlaying;
        _mediaPlayer.Paused -= OnPaused;
        _mediaPlayer.Stopped -= OnStopped;
        _mediaPlayer.EndReached -= OnEndReached;
        _mediaPlayer.LengthChanged -= OnLengthChanged;
        _mediaPlayer.Stop();
        _mediaPlayer.Dispose();
        _currentMedia?.Dispose();
        _libVlc.Dispose();
    }
}
