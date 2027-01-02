using System.Collections.Concurrent;
using System.Net.Http;
using System.Xml.Linq;

namespace PCCast2TV.Helpers;

public enum RokuApp { None, Ours }

// Plays and stops the cast on a Roku over ECP (port 8060), through our Roku app: from the store, or a test copy in the developer slot.
public static class RokuPlayer
{
    const string DevSlot = "dev";
    const string OurName = "PC Cast2TV"; // our app's name on the Roku's app list, however it was installed
    const string StoreId = "890239";
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) // a device's answer can't send the app anywhere else
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 1_000_000 };
    static readonly ConcurrentDictionary<string, string> OurIds = new(); // our app's id on each Roku, from its last app list

    // Whether our app is on the Roku, from its app list (the dev slot copy wins). Null when the list can't be read.
    public static async Task<RokuApp?> PlayerOnAsync(Device d, bool logFailure = true)
    {
        try
        {
            var apps = XDocument.Parse(await Http.GetStringAsync($"http://{d.Ip}:8060/query/apps")).Root.Elements("app").ToList();
            var ours = apps.Where(a => a.Value.Trim() == OurName).OrderBy(a => (string)a.Attribute("id") == DevSlot ? 0 : 1).FirstOrDefault();
            if ((string)ours?.Attribute("id") is { Length: > 0 } id) { OurIds[d.Id] = id; return RokuApp.Ours; }
            return RokuApp.None;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            if (logFailure) Log.Write($"roku: could not read the app list: {ex.GetType().Name}" + (ex is HttpRequestException { StatusCode: { } code } ? $" (answer {(int)code})" : ""));
            return null;
        }
    }

    // Its "Control by mobile apps" setting when that shuts us out (like LIMITED, Roku's default since OS 14.1.4); null when it lets us in.
    public static async Task<string> BlockingModeAsync(Device d)
    {
        try
        {
            var mode = XDocument.Parse(await Http.GetStringAsync($"http://{d.Ip}:8060/query/device-info")).Root?.Element("ecp-setting-mode")?.Value?.Trim().ToLowerInvariant();
            Log.Write($"roku: control by mobile apps is {Log.Outside(mode) ?? "not reported"}");
            return string.IsNullOrEmpty(mode) || mode is "enabled" or "permissive" ? null : Log.Outside(mode).ToUpperInvariant();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            Log.Write($"roku: its control setting couldn't be read: {ex.GetType().Name}");
            return null;
        }
    }

    // Opens our app's store page on the TV (adding it takes one OK on the remote); false when the Roku refuses or doesn't answer.
    public static async Task<bool> OpenStorePageAsync(Device d)
    {
        try
        {
            using var r = await Http.PostAsync($"http://{d.Ip}:8060/install/{StoreId}", null);
            Log.Write($"roku: opened our app's store page on {d.LogName}, answer {(int)r.StatusCode}");
            return r.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Write($"roku: our app's store page request failed: {ex.GetType().Name}");
            return false;
        }
    }

    static string IdOf(Device d) => OurIds.GetValueOrDefault(d.Id, StoreId);

    // Answering at its last address, and still the same Roku (serial matches).
    public static async Task<bool> AnsweringAsync(Device d)
    {
        try
        {
            var (serial, _, _) = await DeviceFinder.RokuInfoAsync(d.Ip, Http);
            bool same = "roku:" + serial == d.Id;
            if (!same) Log.Write($"roku: a different Roku answers at {d.Ip}");
            return same;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            Log.Write($"roku: {d.Ip} not answering: {ex.GetType().Name}");
            return false;
        }
    }

    const string Failed = "DID NOT START PLAYING";
    public const string StillStuck = "STILL STUCK"; // a player error again after the flush; the Caster says why

    // Our app takes the link in url and sends buttons back; null once playing, else what went wrong.
    // A player error (left stuck by a network drop) gets one flush: Home closes our app, then it starts once more.
    public static async Task<string> PlayAsync(Device d, string url, Func<int> piecesServed, Func<bool> stillWanted)
    {
        var (failed, stuck) = await TryPlayAsync(d, url, piecesServed);
        if (!stuck || !stillWanted()) return failed;
        Log.Write("roku: closing our app on the Roku (Home) to clear the player error, then trying once more");
        await StopAsync(d);
        await Task.Delay(2000);
        if (!stillWanted()) return failed;
        (failed, _) = await TryPlayAsync(d, url, piecesServed);
        Log.Write("roku: after closing our app, the second try " + (failed == null ? "played" : "failed too"));
        return failed == null ? null : StillStuck;
    }

    static async Task<(string Failed, bool PlayerError)> TryPlayAsync(Device d, string url, Func<int> piecesServed)
    {
        string link = Uri.EscapeDataString(url);
        try
        {
            using var r = await Http.PostAsync($"http://{d.Ip}:8060/launch/{IdOf(d)}?url={link}", null);
            Log.Write($"roku: our app asked to play, answer {(int)r.StatusCode}");
            if (!r.IsSuccessStatusCode) return (Failed, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Write($"roku: play request failed: {ex.GetType().Name}");
            return (Failed, false);
        }
        // Playing once the Roku says so, or once it is pulling video pieces from us.
        int startPieces = piecesServed();
        string unread = null; // why the Roku's player state last couldn't be read, for the log
        for (int i = 0; i < 24; i++)
        {
            await Task.Delay(500);
            var (state, error, why) = await MediaStateAsync(d);
            unread = why ?? unread;
            if (error) { Log.Write("roku: our app reported a player error"); return (Failed, true); }
            if (state == "play" || piecesServed() - startPieces >= 3)
            {
                Log.Write($"roku: our app playing (state {Log.Outside(state)}, pieces {piecesServed() - startPieces})");
                return (null, false);
            }
        }
        Log.Write($"roku: our app never started (pieces {piecesServed() - startPieces}" + (unread == null ? ")" : $", its player state couldn't be read: {unread})"));
        return (Failed, false);
    }

    // The app on the Roku's screen now (null: home screen); a Roku that doesn't answer throws, so it isn't taken for home.
    static async Task<string> ActiveAppAsync(Device d)
    {
        var x = XDocument.Parse(await Http.GetStringAsync($"http://{d.Ip}:8060/query/active-app"));
        var id = x.Root?.Element("app")?.Attribute("id")?.Value;
        Log.Write($"roku: on screen now: {Log.Outside(id) ?? "home"}");
        return string.IsNullOrEmpty(id) ? null : id;
    }

    static async Task<(string State, bool Error, string Failed)> MediaStateAsync(Device d)
    {
        try
        {
            var x = XDocument.Parse(await Http.GetStringAsync($"http://{d.Ip}:8060/query/media-player"));
            return (x.Root?.Attribute("state")?.Value ?? "", x.Root?.Attribute("error")?.Value == "true", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { return ("", false, ex.GetType().Name); }
    }

    // Back to the Roku home screen, but only if the cast's player is still the one on screen.
    public static async Task StopAsync(Device d)
    {
        try
        {
            var onScreen = await ActiveAppAsync(d);
            if (onScreen != IdOf(d))
            {
                Log.Write($"roku: player no longer on screen (shows {Log.Outside(onScreen) ?? "home"}), left alone");
                return;
            }
            using var r = await Http.PostAsync($"http://{d.Ip}:8060/keypress/Home", null);
            Log.Write($"roku: sent Home, answer {(int)r.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            Log.Write($"roku: stop failed: {ex.GetType().Name}");
        }
    }
}
