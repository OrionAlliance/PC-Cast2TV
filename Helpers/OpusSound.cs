using Concentus;
using Concentus.Enums;

namespace PCCast2TV.Helpers;

// Opus sound, the format Chrome sends a screen's sound in: 16-bit stereo at 48 kHz in, timed 10 ms frames out.
public sealed class OpusSound
{
    public const int Rate = 48000;
    const int FrameSamples = Rate / 100, BitRate = 128_000;

    readonly IOpusEncoder _enc = OpusCodecFactory.CreateEncoder(Rate, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
    readonly SoundEncoder.FrameHandler _onFrame;
    readonly short[] _pcm = new short[FrameSamples * 2];
    readonly byte[] _out = new byte[1500];
    int _filled;          // samples (both sides) waiting in _pcm
    long _sent;           // samples already made into frames, for each frame's time
    bool _broken;         // the encoder failed: a TV on Opus has no sound for the rest of the cast

    public OpusSound(SoundEncoder.FrameHandler onFrame)
    {
        _onFrame = onFrame;
        _enc.Bitrate = BitRate;
        Log.Write("sound: Opus 48000 Hz stereo, for Chromecast mirroring");
    }

    // 16-bit stereo bytes at 48 kHz; called from the sound writer's thread only.
    public void Add(byte[] pcm, int length)
    {
        if (_broken) return;
        for (int i = 0; i + 1 < length; i += 2)
        {
            _pcm[_filled++] = (short)(pcm[i] | pcm[i + 1] << 8);
            if (_filled < _pcm.Length) continue;
            _filled = 0;
            int n;
            try { n = _enc.Encode(_pcm, FrameSamples, _out, _out.Length); }
            catch (OpusException ex)
            {
                Log.Write("sound: the Opus encoder stopped, no sound for the rest of this cast: " + ex.Message);
                _broken = true;
                return;
            }
            if (n > 0) _onFrame(_out[..n], _sent * 90_000 / Rate);
            _sent += FrameSamples;
        }
    }
}
