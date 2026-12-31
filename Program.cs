using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.OutputEncoding = Encoding.UTF8;

const string AudioPlayerPattern =
    "48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 0D ? ? ? ? E8 ? ? ? ? 90 48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 05 ? ? ? ? 48 8D A5 ? ? ? ? 5F 5D C3 CC CC CC CC CC 48 89 4C 24 ? 55 57 48 81 EC ? ? ? ? 48 8D 6C 24 ? 48 8D 7C 24";
const string AudioSchedulePattern = "66 0F 2E 0D ? ? ? ? 7A ? 75 ? 66 0F 2E 15";
const string EmptyStateJson = "{\"songId\":\"\",\"playing\":false}";

var playlistPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "NetEase", "CloudMusic", "WebData", "file", "playingList");

Process? attachedProc = null;
ProcessMemory? mem = null;
nint audioPtr = 0;
nint schedPtr = 0;
string? cachedId = null;
string cachedTitle = "";
string cachedArtist = "";
bool metaLoaded = false;
int metaRetries = 0;
string? lastLog = null;

void LogErrorOnce(string message)
{
    if (string.Equals(lastLog, message, StringComparison.Ordinal)) return;
    lastLog = message;
    Console.Error.WriteLine($"[win-lyrics] {message}");
}

void Detach(string? reason = null)
{
    if (reason != null) LogErrorOnce(reason);
    mem?.Dispose();
    mem = null;
    attachedProc?.Dispose();
    attachedProc = null;
    audioPtr = 0;
    schedPtr = 0;
    cachedId = null;
    cachedTitle = "";
    cachedArtist = "";
    metaLoaded = false;
    metaRetries = 0;
}

bool TryAttach()
{
    var processes = Process.GetProcessesByName("cloudmusic");
    if (processes.Length == 0)
    {
        Detach(null);
        lastLog = null;
        return false;
    }

    var keepAttached = false;
    string? failure = null;

    try
    {
        foreach (var p in processes)
        {
            try
            {
                if (attachedProc != null && !attachedProc.HasExited && p.Id == attachedProc.Id && mem != null && audioPtr != 0 && schedPtr != 0)
                {
                    keepAttached = true;
                    return true;
                }

                nint baseAddr = 0;
                var modules = p.Modules;
                try
                {
                    foreach (ProcessModule m in modules)
                    {
                        if (string.Equals(m.ModuleName, "cloudmusic.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            baseAddr = m.BaseAddress;
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (ProcessModule m in modules) m.Dispose();
                }

                if (baseAddr == 0) continue;

                var pm = new ProcessMemory(p.Id);
                if (!pm.IsValid)
                {
                    var err = pm.OpenError;
                    pm.Dispose();
                    failure = $"OpenProcess failed for cloudmusic pid={p.Id} (win32={err})";
                    continue;
                }

                if (!pm.TryReadTextSection(baseAddr, out var textStart, out var textBlock))
                {
                    pm.Dispose();
                    failure = $"Failed to read cloudmusic.dll .text section (pid={p.Id}, win32={Marshal.GetLastWin32Error()})";
                    continue;
                }

                if (!ProcessMemory.FindPattern(textBlock, textStart, AudioPlayerPattern, out var app))
                {
                    pm.Dispose();
                    failure = $"AudioPlayerPattern not found in cloudmusic.dll (pid={p.Id}; version may be unsupported)";
                    continue;
                }

                if (!ProcessMemory.FindPattern(textBlock, textStart, AudioSchedulePattern, out var asp))
                {
                    pm.Dispose();
                    failure = $"AudioSchedulePattern not found in cloudmusic.dll (pid={p.Id}; version may be unsupported)";
                    continue;
                }

                if (!pm.TryReadInt32(app + 3, out var apRel) || !pm.TryReadInt32(asp + 4, out var spRel))
                {
                    pm.Dispose();
                    failure = $"Failed to read RIP-relative offsets in cloudmusic.dll (pid={p.Id}, win32={Marshal.GetLastWin32Error()})";
                    continue;
                }

                Detach(null);
                audioPtr = app + 3 + apRel + sizeof(int);
                schedPtr = asp + 4 + spRel + sizeof(int);
                mem = pm;
                attachedProc = p;
                keepAttached = true;
                lastLog = null;
                return true;
            }
            catch (Exception ex)
            {
                failure = $"Attach error for cloudmusic pid={p.Id}: {ex.Message}";
            }
        }
    }
    finally
    {
        foreach (var proc in processes)
        {
            if (!ReferenceEquals(proc, attachedProc)) proc.Dispose();
        }
    }

    if (!keepAttached) Detach(failure);
    return false;
}

void LoadMeta(string songId)
{
    if (!string.Equals(songId, cachedId, StringComparison.Ordinal))
    {
        cachedId = songId;
        cachedTitle = "";
        cachedArtist = "";
        metaLoaded = false;
        metaRetries = 0;
    }
    if (metaLoaded || metaRetries >= 15) return;
    metaRetries++;
    try
    {
        if (!File.Exists(playlistPath))
        {
            LogErrorOnce($"playingList not found at {playlistPath}");
            return;
        }
        using var fs = new FileStream(playlistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = JsonDocument.Parse(fs);
        if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String || idEl.GetString() != songId) continue;
            if (!item.TryGetProperty("track", out var track) || track.ValueKind != JsonValueKind.Object) continue;
            cachedTitle = track.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            if (track.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in arts.EnumerateArray())
                {
                    if (a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String && an.GetString() is { } s)
                        names.Add(s);
                }
                cachedArtist = string.Join(",", names);
            }
            metaLoaded = true;
            return;
        }
    }
    catch (Exception ex)
    {
        LogErrorOnce($"LoadMeta failed for songId={songId}: {ex.Message}");
    }
}

bool TryReadSongId(ProcessMemory pm, nint ap, out string songId)
{
    songId = "";
    if (!pm.TryReadInt64(ap, out var info, 0x50)) return false;
    if (info == 0) return true;

    var strPtr = (nint)(info + 0x10);
    if (!pm.TryReadInt64(strPtr, out var len, 0x10)) return false;
    if (len <= 0 || len > 128) return true;

    Span<byte> buf = stackalloc byte[(int)len];
    if (len <= 15)
    {
        if (!pm.TryReadBytes(strPtr, buf)) return false;
    }
    else
    {
        if (!pm.TryReadInt64(strPtr, out var heapPtr) || heapPtr == 0) return false;
        if (!pm.TryReadBytes((nint)heapPtr, buf)) return false;
    }

    var s = Encoding.UTF8.GetString(buf);
    var idx = s.IndexOf('_');
    songId = idx > 0 ? s[..idx] : s;
    return true;
}

var once = args.Contains("--once");
try
{
    while (true)
    {
        try
        {
            if (mem == null || attachedProc == null || attachedProc.HasExited)
            {
                if (attachedProc != null || mem != null) Detach(null);
                TryAttach();
            }

            if (mem != null && audioPtr != 0 && schedPtr != 0)
            {
                if (!mem.TryReadInt32(audioPtr, out var status, 0x60))
                {
                    Detach($"Failed to read playback status (win32={Marshal.GetLastWin32Error()})");
                    Console.WriteLine(EmptyStateJson);
                }
                else if (status == 0)
                {
                    Console.WriteLine(EmptyStateJson);
                }
                else if (!TryReadSongId(mem, audioPtr, out var songId))
                {
                    Detach($"Failed to read songId (win32={Marshal.GetLastWin32Error()})");
                    Console.WriteLine(EmptyStateJson);
                }
                else if (!string.IsNullOrEmpty(songId))
                {
                    LoadMeta(songId);
                    var hasPos = mem.TryReadDouble(schedPtr, out var position);
                    var hasDur = mem.TryReadDouble(audioPtr, out var duration, 0xa8);
                    if (!hasPos || !hasDur)
                    {
                        Detach($"Failed to read playback position/duration (win32={Marshal.GetLastWin32Error()})");
                        Console.WriteLine(EmptyStateJson);
                    }
                    else
                    {
                        var payload = new LyricsPayload(
                            songId,
                            cachedTitle,
                            cachedArtist,
                            position,
                            duration,
                            status == 1,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        Console.WriteLine(JsonSerializer.Serialize(payload, LyricsJsonContext.Default.LyricsPayload));
                    }
                }
                else
                {
                    Console.WriteLine(EmptyStateJson);
                }
            }
            else
            {
                Console.WriteLine(EmptyStateJson);
            }
        }
        catch (Exception ex)
        {
            Detach($"Polling error: {ex.Message}");
            Console.WriteLine(EmptyStateJson);
        }
        Console.Out.Flush();
        if (once) break;
        Thread.Sleep(200);
    }
}
finally
{
    Detach(null);
}

internal sealed record LyricsPayload(
    [property: JsonPropertyName("songId")] string SongId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("position")] double Position,
    [property: JsonPropertyName("duration")] double Duration,
    [property: JsonPropertyName("playing")] bool Playing,
    [property: JsonPropertyName("updatedAt")] long UpdatedAt);

[JsonSerializable(typeof(LyricsPayload))]
internal sealed partial class LyricsJsonContext : JsonSerializerContext;

sealed class ProcessMemory : IDisposable
{
    private const int ProcessVmRead = 0x0010;
    private nint _h;

    public bool IsValid => _h != 0;
    public int OpenError { get; }

    public ProcessMemory(int pid)
    {
        _h = OpenProcess(ProcessVmRead, false, pid);
        OpenError = _h == 0 ? Marshal.GetLastWin32Error() : 0;
    }

    public void Dispose()
    {
        if (_h != 0)
        {
            CloseHandle(_h);
            _h = 0;
        }
    }

    public bool TryReadBytes(nint addr, Span<byte> buf)
    {
        if (_h == 0 || buf.IsEmpty) return false;
        return ReadProcessMemory(_h, addr, ref MemoryMarshal.GetReference(buf), buf.Length, out var read)
            && read == buf.Length;
    }

    public bool TryReadInt16(nint addr, out short value, int off = 0)
    {
        Span<byte> buf = stackalloc byte[2];
        if (!TryReadBytes(addr + off, buf)) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt16LittleEndian(buf);
        return true;
    }

    public bool TryReadInt32(nint addr, out int value, int off = 0)
    {
        Span<byte> buf = stackalloc byte[4];
        if (!TryReadBytes(addr + off, buf)) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt32LittleEndian(buf);
        return true;
    }

    public bool TryReadInt64(nint addr, out long value, int off = 0)
    {
        Span<byte> buf = stackalloc byte[8];
        if (!TryReadBytes(addr + off, buf)) { value = 0; return false; }
        value = BinaryPrimitives.ReadInt64LittleEndian(buf);
        return true;
    }

    public bool TryReadDouble(nint addr, out double value, int off = 0)
    {
        Span<byte> buf = stackalloc byte[8];
        if (!TryReadBytes(addr + off, buf)) { value = 0; return false; }
        value = BinaryPrimitives.ReadDoubleLittleEndian(buf);
        return true;
    }

    public bool TryReadTextSection(nint baseAddr, out nint pStart, out byte[] block)
    {
        pStart = 0;
        block = [];
        if (!TryReadInt32(baseAddr, out var peOffset, 0x3C)) return false;
        var nt = baseAddr + peOffset;
        var fh = nt + 4;
        if (!TryReadInt16(nt, out var sections, 6)) return false;
        if (!TryReadInt16(fh, out var optSize, 16)) return false;

        var cur = fh + 20 + optSize;
        for (int i = 0; i < sections; i++)
        {
            if (TryReadInt64(cur, out var name) && name == 0x747865742E) // ".text"
            {
                if (!TryReadInt32(cur, out var virtualAddr, 12)) return false;
                if (!TryReadInt32(cur, out var virtualSize, 8)) return false;
                if (virtualSize <= 0) return false;
                pStart = baseAddr + virtualAddr;
                block = new byte[virtualSize];
                return TryReadBytes(pStart, block);
            }
            cur += 40;
        }
        return false;
    }

    public static bool FindPattern(byte[] block, nint pStart, string pattern, out nint ptr)
    {
        ptr = 0;
        if (pStart == 0 || block.Length == 0) return false;
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sig = new ushort[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            sig[i] = parts[i].Contains('?') ? (ushort)0xFFFF : Convert.ToByte(parts[i], 16);
        var first = sig[0];
        var max = block.Length - sig.Length;
        for (int i = 0; i <= max; i++)
        {
            if (first != 0xFFFF)
            {
                i = Array.IndexOf(block, (byte)first, i);
                if (i < 0 || i > max) break;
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
    private static extern bool ReadProcessMemory(nint h, nint addr, ref byte buf, int size, out nint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint h);
}
