namespace PCCast2TV.Helpers;

// The cast's recorder: started off the window's thread, and handed to the processor's encoder when the card's gives no video.
public sealed partial class Caster
{
    static readonly TimeSpan VideoWait = TimeSpan.FromSeconds(10);

    // True once there's video for the player; false when the cast has failed or the app closed meanwhile.
    async Task<bool> StartVideoAsync(Device d, PcScreen screen)
    {
        if (!await StartRecorderAsync(d, screen, Encoder)) return false;
        if (d.Kind == DeviceKind.Cast) return true; // mirroring sends live pictures; pieces are only waited for if it falls back to them
        if (await _rec.WaitForVideoAsync(d.TakesHls, VideoWait)) return Phase == Phase.Starting;
        if (Phase != Phase.Starting) return false;
        Log.Write("cast: no video after 10 s: " + _rec.StartNote());
        // A card's encoder can start and still give nothing back (a laptop's built-in AMD chip did): the processor's gets one try.
        if (_rec.Running.OnCard)
        {
            Log.Write("encoder: the card's encoder gave no video, the processor takes over");
            var old = _rec;
            _rec = null;
            old.Dispose();
            if (!await StartRecorderAsync(d, screen, EncoderPicker.Processor())) return false;
            if (await _rec.WaitForVideoAsync(d.TakesHls, VideoWait)) return Phase == Phase.Starting;
            if (Phase != Phase.Starting) return false;
            Log.Write("cast: no video after 10 s: " + _rec.StartNote());
        }
        FailCast("SCREEN CAPTURE DID NOT START · SEE LOG");
        return false;
    }

    // Sets up the recorder only once it's running, so a close meanwhile can't tear it half down; false when it won't start or the app closed.
    async Task<bool> StartRecorderAsync(Device d, PcScreen screen, EncoderChoice enc)
    {
        var rec = new ScreenRecorder();
        _server.BeginCast(d.Ip, rec);
        rec.Died += () => _ui.Post(_ => OnRecorderDied(), null);
        rec.ProtectedVideo += () => _ui.Post(_ => OnProtectedVideo(), null);
        if (!d.TakesHls) rec.LiveChunk += _server.PushLive;
        // A Chromecast's mirroring is capped at what it tells the TV; Roku and DLNA casts aren't.
        try { await Task.Run(() => rec.Start(enc, d.TakesHls ? OutputKind.Hls : OutputKind.LiveTs, d.Kind == DeviceKind.Cast ? MirrorSender.MaxBitRate : 0, screen.Device, d.Kind == DeviceKind.Cast)); }
        catch (InvalidOperationException ex)
        {
            rec.Dispose();
            Log.Write("cast: capture would not start: " + ex.Message);
            if (Phase == Phase.Starting) FailCast("SCREEN CAPTURE DID NOT START");
            return false;
        }
        if (Phase != Phase.Starting) { rec.Dispose(); return false; } // the app closed meanwhile; its cleanup ran without this one
        _rec = rec;
        Encoder = rec.Running; // the window shows what really encodes
        return true;
    }
}
