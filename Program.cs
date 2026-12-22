using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;

const string AudioPlayerPattern =
    "48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 0D ? ? ? ? E8 ? ? ? ? 90 48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 05 ? ? ? ? 48 8D A5 ? ? ? ? 5F 5D C3 CC CC CC CC CC 48 89 4C 24 ? 55 57 48 81 EC ? ? ? ? 48 8D 6C 24 ? 48 8D 7C 24";
const string AudioSchedulePattern = "66 0F 2E 0D ? ? ? ? 7A ? 75 ? 66 0F 2E 15";

var playlistPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "NetEase", "CloudMusic", "WebData", "file", "playingList");

int attachedPid = 0;
ProcessMemory? mem = null;
nint audioPtr = 0;
nint schedPtr = 0;
string? cachedId = null;
string cachedTitle = "";
string cachedArtist = "";

bool TryAttach()
{
    foreach (var p in Process.GetProcessesByName("cloudmusic"))
    {
        try
        {
            if (p.Id == attachedPid && mem != null && audioPtr != 0 && schedPtr != 0)
            {
                return true;
            }
            nint baseAddr = 0;
            foreach (ProcessModule m in p.Modules)
            {
                if (string.Equals(m.ModuleName, "cloudmusic.dll", StringComparison.OrdinalIgnoreCase))
                {
                    baseAddr = m.BaseAddress;
                    break;
                }
            }
            if (baseAddr == 0) continue;

            var pm = new ProcessMemory(p.Id);
            if (!pm.FindPattern(AudioPlayerPattern, baseAddr, out var app)) continue;
            if (!pm.FindPattern(AudioSchedulePattern, baseAddr, out var asp)) continue;

            var apText = app + 3;
            audioPtr = apText + pm.ReadInt32(apText) + sizeof(int);
            var spText = asp + 4;
            schedPtr = spText + pm.ReadInt32(spText) + sizeof(int);
            attachedPid = p.Id;
            mem = pm;
            return true;
        }
        catch { }
    }
    attachedPid = 0;
    mem = null;
    audioPtr = 0;
    schedPtr = 0;
    return false;
}

void LoadMeta(string songId)
{
    if (string.Equals(songId, cachedId, StringComparison.Ordinal)) return;
    try
    {
        if (!File.Exists(playlistPath)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(playlistPath));
        if (!doc.RootElement.TryGetProperty("list", out var list)) return;
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl) || idEl.GetString() != songId) continue;
            if (!item.TryGetProperty("track", out var track)) continue;
            cachedId = songId;
            cachedTitle = track.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (track.TryGetProperty("artists", out var arts))
            {
                var names = new List<string>();
                foreach (var a in arts.EnumerateArray())
                    if (a.TryGetProperty("name", out var an) && an.GetString() is { } s) names.Add(s);
                cachedArtist = string.Join(",", names);
            }
            return;
        }
    }
    catch { }
}

string ReadSongId(ProcessMemory pm, nint ap)
{
    var info = pm.ReadInt64(ap, 0x50);
    if (info == 0) return "";
    var strPtr = (nint)(info + 0x10);
    var len = pm.ReadInt64(strPtr, 0x10);
    if (len <= 0 || len > 128) return "";
    byte[] buf = len <= 15
        ? pm.ReadBytes(strPtr, (int)len)
        : pm.ReadBytes((nint)pm.ReadInt64(strPtr), (int)len);
    var s = Encoding.UTF8.GetString(buf);
    var idx = s.IndexOf('_');
    return idx > 0 ? s[..idx] : s;
}

var once = args.Contains("--once");
while (true)
{
    try
    {
        if (mem == null || attachedPid == 0)
        {
            TryAttach();
        }
        else
        {
            try { _ = Process.GetProcessById(attachedPid); }
            catch { attachedPid = 0; mem = null; TryAttach(); }
        }

        if (mem != null && audioPtr != 0 && schedPtr != 0)
        {
            var status = mem.ReadInt32(audioPtr, 0x60); // 0=Waiting, 1=Playing, 2=Paused
            var songId = status == 0 ? "" : ReadSongId(mem, audioPtr);
            if (!string.IsNullOrEmpty(songId))
            {
                LoadMeta(songId);
                var payload = new
                {
                    songId,
                    title = cachedTitle,
                    artist = cachedArtist,
                    position = mem.ReadDouble(schedPtr),
                    duration = mem.ReadDouble(audioPtr, 0xa8),
                    playing = status == 1,
                    updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                Console.WriteLine(JsonSerializer.Serialize(payload));
            }
            else
            {
                Console.WriteLine("{\"songId\":\"\",\"playing\":false}");
            }
        }
        else
        {
            Console.WriteLine("{\"songId\":\"\",\"playing\":false}");
        }
    }
    catch
    {
        attachedPid = 0;
        mem = null;
        Console.WriteLine("{\"songId\":\"\",\"playing\":false}");
    }
    Console.Out.Flush();
    if (once) break;
    Thread.Sleep(200);
}

sealed class ProcessMemory(int pid)
{
    private readonly nint _h = OpenProcess(0x0010, false, pid);

    public byte[] ReadBytes(nint addr, int len)
    {
        var buf = new byte[len];
        ReadProcessMemory(_h, addr, buf, len, nint.Zero);
        return buf;
    }

    public short ReadInt16(nint addr, int off = 0) => BitConverter.ToInt16(ReadBytes(addr + off, 2), 0);
    public int ReadInt32(nint addr, int off = 0) => BitConverter.ToInt32(ReadBytes(addr + off, 4), 0);
    public long ReadInt64(nint addr, int off = 0) => BitConverter.ToInt64(ReadBytes(addr + off, 8), 0);
    public double ReadDouble(nint addr, int off = 0) => BitConverter.ToDouble(ReadBytes(addr + off, 8), 0);

    public bool FindPattern(string pattern, nint baseAddr, out nint ptr)
    {
        ptr = 0;
        var nt = baseAddr + ReadInt32(baseAddr, 0x3C);
        var fh = nt + 4;
        var sections = ReadInt16(nt, 6);
        var optSize = ReadInt16(fh, 16);
        var cur = fh + 20 + optSize;
        nint pStart = 0;
        byte[] block = [];
        for (int i = 0; i < sections; i++)
        {
            if (ReadInt64(cur) == 0x747865742E) // ".text"
            {
                pStart = baseAddr + ReadInt32(cur, 12);
                block = ReadBytes(pStart, ReadInt32(cur, 8));
                break;
            }
            cur += 40;
        }
        if (pStart == 0 || block.Length == 0) return false;
        var parts = pattern.Split(' ');
        var sig = new ushort[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            sig[i] = parts[i].Contains('?') ? (ushort)0xFFFF : Convert.ToByte(parts[i], 16);
        var first = sig[0];
        var max = block.Length - sig.Length;
        for (int i = 0; i < max; i++)
        {
            if (first != 0xFFFF)
            {
                i = Array.IndexOf(block, (byte)first, i);
                if (i < 0 || i >= max) break;
            }
            bool ok = true;
            for (int j = 1; j < sig.Length; j++)
            {
                if (sig[j] != 0xFFFF && sig[j] != block[i + j]) { ok = false; break; }
            }
            if (ok) { ptr = pStart + i; return true; }
        }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint h, nint addr, byte[] buf, int size, nint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(int access, bool inherit, int pid);
}
