using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SoundPlayerChiyomaru.Core.Decoding;

/// <summary>
/// xiphcodecs.dll（libvorbisfile と libopusfile。native/README.md）の関数。
/// ファイルはパスで渡さず、C# で開いたストリームを読み出しの関数で渡す。opusfile はパスを UTF-8 で受け取るが、
/// 絵文字などを含むパスを開けない。libvorbisfile の ov_fopen は ANSI の文字コードでしか開けない。
/// </summary>
internal static unsafe class XiphNative
{
    private const string Library = "xiphcodecs";

    public const int Hole = -3;

    [StructLayout(LayoutKind.Sequential)]
    public struct OvCallbacks
    {
        public delegate* unmanaged[Cdecl]<void*, nuint, nuint, void*, nuint> Read;
        public delegate* unmanaged[Cdecl]<void*, long, int, int> Seek;
        public delegate* unmanaged[Cdecl]<void*, int> Close;
        public delegate* unmanaged[Cdecl]<void*, int> Tell;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct OpusFileCallbacks
    {
        public delegate* unmanaged[Cdecl]<void*, byte*, int, int> Read;
        public delegate* unmanaged[Cdecl]<void*, long, int, int> Seek;
        public delegate* unmanaged[Cdecl]<void*, long> Tell;
        public delegate* unmanaged[Cdecl]<void*, int> Close;
    }

    /// <summary>vorbis_info の先頭（version、channels、rate）。rate は C の long なので、Windows では 32 ビット。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VorbisInfo
    {
        public int Version;
        public int Channels;
        public int Rate;
    }

    [DllImport(Library)] public static extern IntPtr xc_ov_open(IntPtr datasource, OvCallbacks callbacks, out int error);
    [DllImport(Library)] public static extern void xc_ov_close(IntPtr vf);
    [DllImport(Library)] public static extern VorbisInfo* ov_info(IntPtr vf, int link);
    [DllImport(Library)] public static extern int ov_streams(IntPtr vf);
    [DllImport(Library)] public static extern long ov_pcm_total(IntPtr vf, int link);
    [DllImport(Library)] public static extern long ov_pcm_tell(IntPtr vf);
    [DllImport(Library)] public static extern int ov_pcm_seek(IntPtr vf, long position);
    [DllImport(Library)] public static extern int ov_read_float(IntPtr vf, float*** pcm, int samples, int* bitstream);

    [DllImport(Library)] public static extern IntPtr op_open_callbacks(IntPtr stream, OpusFileCallbacks* callbacks, byte* initialData, nuint initialBytes, out int error);
    [DllImport(Library)] public static extern void op_free(IntPtr of);
    [DllImport(Library)] public static extern int op_channel_count(IntPtr of, int link);
    [DllImport(Library)] public static extern int op_link_count(IntPtr of);
    [DllImport(Library)] public static extern long op_pcm_total(IntPtr of, int link);
    [DllImport(Library)] public static extern long op_pcm_tell(IntPtr of);
    [DllImport(Library)] public static extern int op_pcm_seek(IntPtr of, long offset);
    [DllImport(Library)] public static extern int op_read_float(IntPtr of, float* pcm, int bufferSize, int* link);

    public static OvCallbacks VorbisCallbacks => new()
    {
        Read = &VorbisRead,
        Seek = &StreamSeek,
        Close = null,
        Tell = &VorbisTell,
    };

    public static OpusFileCallbacks OpusCallbacks => new()
    {
        Read = &OpusRead,
        Seek = &StreamSeek,
        Tell = &OpusTell,
        Close = null,
    };

    // 以下は C から呼ばれる。例外を C の側へ投げられないので、失敗はライブラリの決まりの値で返す。読み出しの例外は XiphSource に残す。
    // datasource は、XiphSource の GCHandle。

    private static XiphSource SourceOf(void* datasource) => (XiphSource)GCHandle.FromIntPtr((IntPtr)datasource).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint VorbisRead(void* buffer, nuint size, nuint count, void* datasource)
    {
        try
        {
            if (size == 0)
            {
                return 0;
            }
            int bytes = (int)Math.Min((ulong)size * count, int.MaxValue);
            int read = SourceOf(datasource).Stream.ReadAtLeast(new Span<byte>(buffer, bytes), bytes, throwOnEndOfStream: false);
            return (nuint)read / size;
        }
        catch (Exception ex)
        {
            SourceOf(datasource).Fail(ex);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpusRead(void* datasource, byte* buffer, int bytes)
    {
        try
        {
            return SourceOf(datasource).Stream.Read(new Span<byte>(buffer, bytes));
        }
        catch (Exception ex)
        {
            SourceOf(datasource).Fail(ex);
            return -1;
        }
    }

    /// <summary>whence は C の SEEK_SET（0）・SEEK_CUR（1）・SEEK_END（2）で、SeekOrigin と同じ値。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StreamSeek(void* datasource, long offset, int whence)
    {
        try
        {
            SourceOf(datasource).Stream.Seek(offset, (SeekOrigin)whence);
            return 0;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>libvorbisfile の tell は C の long（Windows では 32 ビット）を返す。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VorbisTell(void* datasource)
    {
        try
        {
            long position = SourceOf(datasource).Stream.Position;
            return position <= int.MaxValue ? (int)position : -1;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long OpusTell(void* datasource)
    {
        try
        {
            return SourceOf(datasource).Stream.Position;
        }
        catch (Exception)
        {
            return -1;
        }
    }
}

/// <summary>
/// ライブラリの読み出しの関数に渡す、読み出すストリームと、そこで起きた例外。
/// libvorbisfile は、読み出しの関数が 0 を返すと、C の errno が立っていなければファイルの終わりとみなす。errno は DLL の中の
/// C の実行時ライブラリのもので C# からは立てられないので、読み出しの失敗は、ライブラリの戻り値ではなくここで知る。
/// </summary>
internal sealed class XiphSource(Stream stream)
{
    public Stream Stream { get; } = stream;

    public Exception? Error { get; private set; }

    public void Fail(Exception ex) => Error ??= ex;

    /// <summary>読み出しの関数で例外が起きていたら、それを中に入れた IOException を投げる。</summary>
    public void ThrowIfFailed()
    {
        if (Error is { } error)
        {
            throw new IOException(error.Message, error);
        }
    }
}
