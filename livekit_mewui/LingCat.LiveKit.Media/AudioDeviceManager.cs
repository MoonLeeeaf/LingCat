using System.Runtime.InteropServices;
using System.Diagnostics;

namespace LingCat.LiveKit.Media;

public sealed record AudioDevices(IReadOnlyList<string> Inputs, IReadOnlyList<string> Outputs);

public static class AudioDeviceManager
{
    private static readonly object Gate = new();
    private static bool _initialized;

    private static void Initialize()
    {
        if (_initialized) return;
        if (Sdl.Init(0x10) != 0) throw Sdl.Error(); // SDL_INIT_AUDIO
        _initialized = true;
    }

    public static AudioDevices Enumerate()
    {
        lock (Gate)
        {
            Initialize();
            return new(Names(1), Names(0));
        }
    }

    private static string[] Names(int capture) => Enumerable.Range(0, Math.Max(0, Sdl.Count(capture)))
        .Select(i => Marshal.PtrToStringUTF8(Sdl.Name(i, capture))).OfType<string>().Distinct().ToArray();

    internal static uint Open(string? name, bool capture)
    {
        lock (Gate)
        {
            Initialize();
            var spec = new Sdl.AudioSpec { Frequency = 48000, Format = BitConverter.IsLittleEndian ? (ushort)0x8010 : (ushort)0x9010,
                Channels = 1, Samples = 512 };
            var id = Sdl.Open(string.IsNullOrWhiteSpace(name) ? null : name, capture ? 1 : 0, in spec, IntPtr.Zero, 0);
            if (id == 0) throw Sdl.Error();
            Sdl.Pause(id, 0);
            return id;
        }
    }
}

public sealed class AudioCapture(string? device) : IDisposable
{
    private readonly uint _id = AudioDeviceManager.Open(device, true);

    public async Task ReadAsync(short[] samples, CancellationToken token)
    {
        uint size = checked((uint)samples.Length * 2);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Sdl.Status(_id) != 1) throw Sdl.Error();
            uint available = Sdl.Size(_id);
            if (available > 9600) Sdl.Clear(_id); // Discard stale capture after a stall (100 ms).
            else if (available >= size && Read(samples, size) == size) return;
            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                throw new IOException("麦克风没有返回音频。请检查设备和系统权限。");
            await Task.Delay(2, token).ConfigureAwait(false);
        }
    }

    private unsafe uint Read(short[] samples, uint size)
    {
        fixed (short* ptr = samples) return Sdl.Dequeue(_id, (nint)ptr, size);
    }

    public void Dispose() => Sdl.Close(_id);
}

public sealed class AudioPlayback(string? device) : IDisposable
{
    private readonly uint _id = AudioDeviceManager.Open(device, false);
    public uint QueuedBytes => Sdl.Status(_id) == 1 ? Sdl.Size(_id) : throw Sdl.Error();
    public unsafe void Write(ReadOnlySpan<short> samples)
    {
        if (Sdl.Status(_id) != 1) throw Sdl.Error();
        fixed (short* ptr = samples)
            if (Sdl.Queue(_id, (nint)ptr, checked((uint)samples.Length * 2)) != 0) throw Sdl.Error();
    }
    public void Dispose() => Sdl.Close(_id);
}

internal static class Sdl
{
    private const string Library = "LingCat.SDL2";
    private static readonly Lazy<nint> Handle = new(LoadLibrary, LazyThreadSafetyMode.PublicationOnly);

    static Sdl() => NativeLibrary.SetDllImportResolver(typeof(Sdl).Assembly, (name, _, _) => name == Library ? Handle.Value : 0);

    private static nint LoadLibrary()
    {
        string[] candidates = OperatingSystem.IsWindows() ? ["SDL2.dll"] : OperatingSystem.IsMacOS()
            ? ["libSDL2-2.0.0.dylib", "libSDL2.dylib", "/opt/homebrew/lib/libSDL2.dylib", "/usr/local/lib/libSDL2.dylib"]
            : ["libSDL2-2.0.so.0", "libSDL2.so"];
        foreach (var candidate in candidates)
            if ((!Path.IsPathRooted(candidate) && NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, candidate), out var handle)) ||
                NativeLibrary.TryLoad(candidate, out handle)) return handle;
        throw new DllNotFoundException("请安装 SDL2 运行库，或将它放在应用程序目录中。");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioSpec
    {
        public int Frequency;
        public ushort Format;
        public byte Channels, Silence;
        public ushort Samples, Padding;
        public uint Size;
        public nint Callback, UserData;
    }

    internal static IOException Error() => new(Marshal.PtrToStringUTF8(GetError()) is { Length: > 0 } message ? message : "SDL2 音频设备不可用。");
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_InitSubSystem")] internal static extern int Init(uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetError")] private static extern nint GetError();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetNumAudioDevices")] internal static extern int Count(int capture);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetAudioDeviceName")] internal static extern nint Name(int index, int capture);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_OpenAudioDevice")] internal static extern uint Open([MarshalAs(UnmanagedType.LPUTF8Str)] string? name, int capture, in AudioSpec desired, nint obtained, int allowed);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_PauseAudioDevice")] internal static extern void Pause(uint id, int pause);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetAudioDeviceStatus")] internal static extern int Status(uint id);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetQueuedAudioSize")] internal static extern uint Size(uint id);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_DequeueAudio")] internal static extern uint Dequeue(uint id, nint data, uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_QueueAudio")] internal static extern int Queue(uint id, nint data, uint bytes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_ClearQueuedAudio")] internal static extern void Clear(uint id);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_CloseAudioDevice")] internal static extern void Close(uint id);
}
