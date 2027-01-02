using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PCCast2TV.Helpers;

public enum OutputKind { Hls, LiveTs }

// The whole cast inside the app: screen grab, H.264, AAC and Opus encoders, then pieces, a live stream, or mirrored frames.
public sealed class ScreenRecorder : IDisposable
{
    public const string PlaylistName = "index.m3u8", MasterName = "master.m3u8"; // the live list, and the master over it
    public static readonly Regex PieceName = new(@"^seg_(\d{5,9})\.ts$"); // 6 digits from piece 100000, 27 h 46 min in

    ScreenGrabber _grab;
    VideoEncoder _video;
    SoundCapture _sound;
    SoundEncoder _aac;
    OpusSound _opus;      // Cast mirroring only: the sound format Chrome sends
    TsWriter _ts;
    volatile MirrorSender _mirror;
    volatile bool _stopping, _dead, _piecesToo;
    long _mirrorBytes;
    TimeSpan _cpuSeen;
    DateTime _cpuSeenAt;

    public bool HasSound { get; private set; }
    public EncoderChoice Running { get; private set; } // the encoder actually in use: the processor's if the card's wouldn't start
    public event Action Died;                    // the screen grab or the encoder stopped on its own
    public event Action<byte[], int> LiveChunk;  // live stream bytes as they come out (buffer is reused)
    public event Action ProtectedVideo;          // Windows blacked out DRM protected video on the screen

    public long EncodedBytes => (_ts?.Bytes ?? 0) + Interlocked.Read(ref _mirrorBytes);

    // Sends the frames to a Chromecast's mirroring (null: none), and into pieces too while it's on trial.
    public void MirrorTo(MirrorSender m, bool piecesToo)
    {
        _piecesToo = piecesToo;
        _mirror = m;
        if (_video != null) _video.KeysEverySecond = m == null || piecesToo;
    }
    public (int Width, int Height) Size => _grab == null ? default : (_grab.Width, _grab.Height);
    public int SoundRate => _sound?.Rate ?? 0;
    public bool HasOpus => _opus != null;
    public void ForceKey() => _video?.ForceKey();
    public void SetBitRate(int bps) => _video?.SetBitRate(bps);
    public string EncoderRate => _video?.RateNote;

    // The pieces and the live list, for the server; null until there is one.
    public string Playlist => _ts?.Playlist;
    public string Master => _ts?.Master;
    public byte[] Piece(int index) => _ts?.Piece(index);
    public int? NewestPiece => _ts?.Newest;

    // The screen clock's counts since the last call: ticks, new pictures, late ticks, and whether the encoder kept up.
    public (int Ticks, int NewPictures, int Late, double LongestWakeMs, int ScreenUpdates, int HeldBack, int MostWaiting, int Resyncs) TakeGrabCounts()
        => _grab?.TakeCounts() ?? default;

    // This app's share of the whole processor since the last call, in percent (the grab, sound and pieces all run here).
    public double TakeCpuPercent()
    {
        var used = Process.GetCurrentProcess().TotalProcessorTime;
        var now = DateTime.UtcNow;
        double pct = _cpuSeenAt == default ? 0
            : (used - _cpuSeen).TotalMilliseconds / (now - _cpuSeenAt).TotalMilliseconds / Environment.ProcessorCount * 100;
        (_cpuSeen, _cpuSeenAt) = (used, now);
        return pct;
    }

    // Run off the window's thread (Windows' media parts need it); maxBitRate 0: no cap. Throws, saying why, if the encoder won't start.
    public void Start(EncoderChoice enc, OutputKind kind, int maxBitRate, string screen, bool opusToo)
    {
        try
        {
            VideoEncoder.EnsureStarted();
            _grab = new ScreenGrabber(enc.Fps, screen);
            _video = new VideoEncoder(_grab, enc.Fps, maxBitRate, OnVideo);
            if (enc.OnCard && !_video.Open(enc.Vendor, true))
            {
                // The processor's encoder can't keep up at 60, so the screen grab starts over at its 30.
                Log.Write("encoder: the card's encoder would not start, the processor takes over");
                _video.Dispose();
                _grab.Dispose();
                enc = EncoderPicker.Processor();
                _grab = new ScreenGrabber(enc.Fps, screen);
                _video = new VideoEncoder(_grab, enc.Fps, maxBitRate, OnVideo);
            }
            if (!enc.OnCard && !_video.Open(null, false)) throw new InvalidOperationException("no H.264 encoder would start");
            Running = enc;
            _sound = new SoundCapture();
            HasSound = _sound.Open();
            if (HasSound)
            {
                try { _aac = new SoundEncoder(_sound.Rate, OnAudio); }
                catch (InvalidOperationException ex)
                {
                    Log.Write("sound: " + ex.Message);
                    _sound.Dispose();
                    _sound = null;
                    HasSound = false;
                }
            }
            if (HasSound && opusToo && _sound.Rate == OpusSound.Rate) _opus = new OpusSound(OnOpus);
            _ts = new TsWriter(kind, HasSound);
            _ts.Live += (b, n) => LiveChunk?.Invoke(b, n);
            _video.Died += OnDied;
            _grab.Died += OnDied;
            _grab.FirstPicture += () => _sound?.StartClock();
            _grab.ProtectedVideo += () => ProtectedVideo?.Invoke();
            if (HasSound) _sound.Start((d, n) => { _aac.Add(d, n); _opus?.Add(d, n); });
            _video.Start();
            _grab.Start();
        }
        catch (SharpGen.Runtime.SharpGenException ex) { throw new InvalidOperationException(ex.Message, ex); }
    }

    void OnVideo(byte[] frame, long pts, bool key)
    {
        var m = _mirror;
        if (m == null || _piecesToo) _ts.AddVideo(frame, pts, key);
        if (m == null) return;
        Interlocked.Add(ref _mirrorBytes, frame.Length);
        m.AddVideo(frame, pts, key);
    }

    void OnAudio(byte[] frame, long pts)
    {
        var m = _mirror;
        if (m == null || _piecesToo) _ts.AddAudio(frame, pts);
        if (m == null || !m.HasSound || m.WantsOpus) return; // a TV that turned the sound down isn't sent it, so it isn't counted either
        Interlocked.Add(ref _mirrorBytes, frame.Length);
        m.AddAudio(frame, pts);
    }

    void OnOpus(byte[] frame, long pts)
    {
        var m = _mirror;
        if (m == null || !m.WantsOpus) return;
        Interlocked.Add(ref _mirrorBytes, frame.Length);
        m.AddAudio(frame, pts);
    }

    void OnDied()
    {
        if (_stopping) return;
        _dead = true;
        Died?.Invoke();
    }

    // Where a start stalled: what the grab copied, what went into and came out of the encoder, and what was packed.
    public string StartNote()
    {
        var g = _grab?.TakeCounts() ?? default;
        var (fed, made) = _video?.Counts ?? default;
        return $"{g.Ticks} ticks ({g.NewPictures} new pictures), {fed} pictures into the {Running?.Label ?? "encoder"}, {made} frames out, {_ts?.Bytes ?? 0} bytes packed, {_ts?.Listed ?? 0} pieces listed";
    }

    // True once there's video for the player: 2 finished pieces listed (Roku, Chromecast), or live bytes flowing (DLNA).
    public async Task<bool> WaitForVideoAsync(bool hls, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !_dead)
        {
            if (hls ? (_ts?.Listed ?? 0) >= 2 : (_ts?.Bytes ?? 0) > 0) return true;
            await Task.Delay(200);
        }
        return false;
    }

    // Stops the clock first, then the sound, then the encoder (it finishes what's in line), then lets the card go.
    public void Dispose()
    {
        _stopping = true;
        _grab?.Stop();
        _sound?.Dispose();
        _video?.Dispose();
        _aac?.Dispose();
        _ts?.Close();
        _grab?.Dispose();
    }
}
