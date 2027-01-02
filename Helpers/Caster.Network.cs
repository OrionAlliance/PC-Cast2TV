namespace PCCast2TV.Helpers;

// What the status line says when the network is the problem: gone, dropped during a cast, or too weak for the Roku to start.
public sealed partial class Caster
{
    string _lastLink = "WI-FI"; // how this PC last reached the TV, so a lost link is named right
    bool _droppedThisCast;      // the network went away while this cast was starting or on

    string LinkWord => _lastLink == "WIRED" ? "NETWORK" : "WI-FI";

    // Null while the PC has a home network; otherwise the line to show.
    string NetworkGone(Device d) => HomeNetwork.Link(d?.Ip) == null ? $"NO {LinkWord} · CHECK YOUR CONNECTION" : null;

    // Null unless the network dropped during this cast (or is gone now); the TV going quiet is then why it ended.
    string DroppedLine => _droppedThisCast || PcLink == null ? $"{LinkWord} DROPPED · CAST ENDED" : null;

    // Remembers how the PC reaches the TV; a lost link while casting is noted for the cast's end.
    void NoteLink()
    {
        if (PcLink != null) _lastLink = PcLink;
        else if (Phase is Phase.Starting or Phase.Casting)
        {
            _droppedThisCast = true;
            Log.Write("network: dropped during the cast");
        }
    }

    // The Roku app errored again after the app closed and reopened it: on Wi-Fi at either end, that's a weak signal.
    void FailStillStuck(Device d)
    {
        if (_lastLink == "WIRED" && LinkOf(d) == "WIRED") FailCast("DID NOT START PLAYING", d);
        else FailCast("WEAK WI-FI · MOVE CLOSER TO THE ROUTER");
    }
}
