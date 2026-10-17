using System.Runtime.InteropServices;
using NAudio.Wave;
using SoundPlayerChiyomaru.Core.Localization;

namespace SoundPlayerChiyomaru.Core.Decoding;

/// <summary>
/// Ogg Vorbis・Ogg Opus を、libvorbisfile・libopusfile でデコードする（SPEC 3.1）。中身が Vorbis か Opus かは、拡張子ではなく
/// ファイルの先頭で見分ける（.ogg に Opus が入っていることがある）。
/// </summary>
public sealed class XiphDecoderFactory : IAudioDecoderFactory
{
    /// <summary>種類を見分けるために読む先頭の大きさ。最初のページ（識別ヘッダー 1 つ）が収まる。</summary>
    private const int ProbeBytes = 128;

    public string Name => "Xiph (Vorbis / Opus)";

    public IReadOnlyList<string> Extensions { get; } = [".ogg", ".oga", ".opus"];

    public bool IsFallback => false;

    public IAudioDecoder Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            Span<byte> head = stackalloc byte[ProbeBytes];
            head = head[..stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)];
            stream.Position = 0;

            if (head.IndexOf("OpusHead"u8) >= 0)
            {
                return OpusFileDecoder.Open(stream);
            }
            if (head.IndexOf("\u0001vorbis"u8) >= 0)
            {
                return VorbisFileDecoder.Open(stream);
            }
            throw new NotSupportedException(UiLanguage.Text("Vorbis でも Opus でもありません", "Neither Vorbis nor Opus"));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}

/// <summary>Vorbis・Opus のデコーダーに共通の部分。出力は float で、チャンネルは WAVE の並びにそろえる。</summary>
public abstract class XiphDecoder : IAudioDecoder
{
    /// <summary>
    /// Vorbis・Opus のチャンネルの並び（Vorbis I の仕様。Opus のチャンネルの割り当て 1 も同じ）から、
    /// WAVE の標準の並び（MultichannelFormat.DefaultChannelMask）へ並べ替えるための表。
    /// WAVE の i 番目に入れるのが、元の何番目か。2 チャンネル以下と 4 チャンネルは同じ並び。
    /// </summary>
    private static readonly int[]?[] ToWaveOrder =
    [
        null, null, null,
        [0, 2, 1],                // L C R → L R C
        null,                     // FL FR RL RR
        [0, 2, 1, 3, 4],          // FL C FR RL RR → FL FR C RL RR
        [0, 2, 1, 5, 3, 4],       // FL C FR RL RR LFE → FL FR C LFE RL RR
        [0, 2, 1, 6, 5, 3, 4],    // FL C FR SL SR RC LFE → FL FR C LFE RC SL SR
        [0, 2, 1, 7, 5, 6, 3, 4], // FL C FR SL SR RL RR LFE → FL FR C LFE RL RR SL SR
    ];

    private readonly XiphSource source;
    private readonly GCHandle handle;
    private readonly long totalFrames;
    private readonly int[]? order;
    private float[] reorderBuffer = [];
    private bool disposed;

    /// <summary>連結されたストリームの途中で、チャンネル数かサンプルレートが変わった。そこを曲の終わりとして扱う。</summary>
    private bool formatChanged;

    /// <summary>
    /// 曲の終わりちょうどへシークした。opusfile は終わりちょうどへのシークを受け付けない（範囲外とする）ので、
    /// ライブラリにはシークさせず、次にシークするまで何も読まない状態にする。
    /// </summary>
    private bool atEnd;

    /// <param name="handle">ライブラリの読み出しの関数に渡した、<paramref name="source"/> の GCHandle。閉じるときに解放する。</param>
    private protected XiphDecoder(XiphSource source, GCHandle handle, int sampleRate, int channels, long totalFrames)
    {
        this.source = source;
        this.handle = handle;
        this.totalFrames = Math.Max(0, totalFrames);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        order = channels < ToWaveOrder.Length ? ToWaveOrder[channels] : null;
    }

    public WaveFormat WaveFormat { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds((double)totalFrames / WaveFormat.SampleRate);

    public TimeSpan Position
    {
        get => atEnd ? Duration : TimeSpan.FromSeconds((double)Math.Max(0, TellFrames()) / WaveFormat.SampleRate);
        set
        {
            // TimeSpan は 100ns 単位なので、フレームの位置へ戻すときに切り捨てると 1 フレーム手前になることがある。
            long frame = Math.Clamp((long)Math.Round(value.TotalSeconds * WaveFormat.SampleRate), 0, totalFrames);
            formatChanged = false;
            atEnd = frame == totalFrames && frame > 0;
            if (atEnd)
            {
                return;
            }
            int result = SeekFrames(frame);
            source.ThrowIfFailed();
            if (result != 0)
            {
                throw new IOException(UiLanguage.Text($"シークできません（{result}）", $"Cannot seek ({result})"));
            }
        }
    }

    public int Read(Span<byte> buffer)
    {
        int channels = WaveFormat.Channels;
        int frameBytes = sizeof(float) * channels;
        Span<float> samples = MemoryMarshal.Cast<byte, float>(buffer[..(buffer.Length / frameBytes * frameBytes)]);
        int written = 0;
        while (written < samples.Length && !formatChanged && !atEnd)
        {
            int frames = ReadFrames(samples[written..], out bool sameFormat);
            if (frames <= 0)
            {
                // 読み出しで例外が起きていれば、それを伝える。libvorbisfile は、読み出しの失敗をファイルの終わりとして返すため。
                source.ThrowIfFailed();
            }
            if (!sameFormat)
            {
                formatChanged = true;
                break;
            }
            if (frames == XiphNative.Hole)
            {
                // データの欠け（壊れたページなど）。ライブラリの決まりどおり、飛ばして続きを読む。
                continue;
            }
            if (frames < 0)
            {
                throw new IOException(UiLanguage.Text($"デコードできません（{frames}）", $"Cannot decode ({frames})"));
            }
            if (frames == 0)
            {
                break;
            }
            Reorder(samples.Slice(written, frames * channels), channels);
            written += frames * channels;
        }
        return written * sizeof(float);
    }

    /// <summary>フレーム単位で読む。データの欠けは <see cref="XiphNative.Hole"/>、そのほかの失敗は負の値を返す。</summary>
    /// <param name="sameFormat">読んだ部分が、開いたときと同じチャンネル数・サンプルレートか。違えば何も書かない。</param>
    private protected abstract int ReadFrames(Span<float> destination, out bool sameFormat);

    private protected abstract long TellFrames();

    private protected abstract int SeekFrames(long frame);

    private protected abstract void CloseNative();

    private void Reorder(Span<float> samples, int channels)
    {
        if (order is null)
        {
            return;
        }
        if (reorderBuffer.Length < channels)
        {
            reorderBuffer = new float[channels];
        }
        for (int start = 0; start < samples.Length; start += channels)
        {
            Span<float> frame = samples.Slice(start, channels);
            frame.CopyTo(reorderBuffer);
            for (int i = 0; i < channels; i++)
            {
                frame[i] = reorderBuffer[order[i]];
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        // ライブラリは閉じるときにも読み出しの関数を呼ぶことがある。GCHandle とストリームは、閉じた後で手放す。
        CloseNative();
        handle.Free();
        source.Stream.Dispose();
    }
}

internal sealed unsafe class VorbisFileDecoder : XiphDecoder
{
    private readonly IntPtr vf;
    private readonly int channels;
    private readonly int rate;
    private int checkedLink;

    private VorbisFileDecoder(XiphSource source, GCHandle handle, IntPtr vf, XiphNative.VorbisInfo info)
        : base(source, handle, info.Rate, info.Channels, PlayableFrames(vf, info))
    {
        this.vf = vf;
        channels = info.Channels;
        rate = info.Rate;
        checkedLink = 0;
    }

    /// <summary>開く。失敗したら例外を投げる（ストリームは呼び出し側が閉じる）。</summary>
    public static VorbisFileDecoder Open(Stream stream)
    {
        var source = new XiphSource(stream);
        GCHandle handle = GCHandle.Alloc(source);
        IntPtr vf = IntPtr.Zero;
        try
        {
            vf = XiphNative.xc_ov_open(GCHandle.ToIntPtr(handle), XiphNative.VorbisCallbacks, out int error);
            source.ThrowIfFailed();
            if (vf == IntPtr.Zero)
            {
                throw new InvalidDataException(UiLanguage.Text($"Vorbis のファイルとして開けません（{error}）", $"Cannot open as Vorbis ({error})"));
            }
            XiphNative.VorbisInfo* info = XiphNative.ov_info(vf, 0);
            if (info == null || info->Channels <= 0 || info->Rate <= 0)
            {
                throw new InvalidDataException(UiLanguage.Text("Vorbis の形式を読めません", "Cannot read the Vorbis format"));
            }
            // 連結されたファイルで、最初の曲の音声が 1 ページに収まっていると、開いた直後の読み出しが 2 曲目から始まる
            // （libvorbisfile 1.3.7。開くときの位置合わせがそのページを読み飛ばす）。頭へシークし直せば最初の曲から読める。
            int seek = XiphNative.ov_pcm_seek(vf, 0);
            source.ThrowIfFailed();
            if (seek != 0)
            {
                throw new InvalidDataException(UiLanguage.Text($"Vorbis のファイルの頭へ戻れません（{seek}）", $"Cannot seek to the start of the Vorbis file ({seek})"));
            }
            return new VorbisFileDecoder(source, handle, vf, *info);
        }
        catch
        {
            if (vf != IntPtr.Zero)
            {
                XiphNative.xc_ov_close(vf);
            }
            handle.Free();
            throw;
        }
    }

    /// <summary>頭から、最初の曲と同じ形式が続く曲（連結されたファイルの論理ストリーム）だけの長さ。再生もそこで終わる。</summary>
    private static long PlayableFrames(IntPtr vf, XiphNative.VorbisInfo first)
    {
        long total = 0;
        int links = XiphNative.ov_streams(vf);
        for (int link = 0; link < links; link++)
        {
            XiphNative.VorbisInfo* info = XiphNative.ov_info(vf, link);
            if (info == null || info->Channels != first.Channels || info->Rate != first.Rate)
            {
                break;
            }
            total += Math.Max(0, XiphNative.ov_pcm_total(vf, link));
        }
        return total;
    }

    private protected override int ReadFrames(Span<float> destination, out bool sameFormat)
    {
        float** pcm;
        int link;
        int frames = XiphNative.ov_read_float(vf, &pcm, destination.Length / channels, &link);
        sameFormat = true;
        if (frames <= 0)
        {
            return frames;
        }
        if (link != checkedLink)
        {
            XiphNative.VorbisInfo* info = XiphNative.ov_info(vf, link);
            sameFormat = info != null && info->Channels == channels && info->Rate == rate;
            if (!sameFormat)
            {
                return 0;
            }
            checkedLink = link;
        }

        // 結果はチャンネルごとの配列で返る。交互の並びにする。
        for (int c = 0; c < channels; c++)
        {
            float* channel = pcm[c];
            for (int i = 0; i < frames; i++)
            {
                destination[i * channels + c] = channel[i];
            }
        }
        return frames;
    }

    private protected override long TellFrames() => XiphNative.ov_pcm_tell(vf);

    private protected override int SeekFrames(long frame) => XiphNative.ov_pcm_seek(vf, frame);

    private protected override void CloseNative() => XiphNative.xc_ov_close(vf);
}

/// <summary>出力は常に 48kHz（Opus の決まり）。曲の頭の捨て分・終わりの切り詰め・ヘッダーの音量の補正はライブラリが行う。</summary>
internal sealed unsafe class OpusFileDecoder : XiphDecoder
{
    private const int SampleRate = 48000;

    private readonly IntPtr of;
    private readonly int channels;
    private int checkedLink;

    private OpusFileDecoder(XiphSource source, GCHandle handle, IntPtr of, int channels)
        : base(source, handle, SampleRate, channels, PlayableFrames(of, channels))
    {
        this.of = of;
        this.channels = channels;
        checkedLink = 0;
    }

    /// <summary>頭から、最初の曲と同じチャンネル数が続く曲だけの長さ。再生もそこで終わる。</summary>
    private static long PlayableFrames(IntPtr of, int channels)
    {
        long total = 0;
        int links = XiphNative.op_link_count(of);
        for (int link = 0; link < links && XiphNative.op_channel_count(of, link) == channels; link++)
        {
            total += Math.Max(0, XiphNative.op_pcm_total(of, link));
        }
        return total;
    }

    /// <summary>開く。失敗したら例外を投げる（ストリームは呼び出し側が閉じる）。</summary>
    public static OpusFileDecoder Open(Stream stream)
    {
        var source = new XiphSource(stream);
        GCHandle handle = GCHandle.Alloc(source);
        IntPtr of = IntPtr.Zero;
        try
        {
            XiphNative.OpusFileCallbacks callbacks = XiphNative.OpusCallbacks;
            of = XiphNative.op_open_callbacks(GCHandle.ToIntPtr(handle), &callbacks, null, 0, out int error);
            source.ThrowIfFailed();
            if (of == IntPtr.Zero)
            {
                throw new InvalidDataException(UiLanguage.Text($"Opus のファイルとして開けません（{error}）", $"Cannot open as Opus ({error})"));
            }
            int channels = XiphNative.op_channel_count(of, 0);
            if (channels <= 0)
            {
                throw new InvalidDataException(UiLanguage.Text("Opus の形式を読めません", "Cannot read the Opus format"));
            }
            return new OpusFileDecoder(source, handle, of, channels);
        }
        catch
        {
            if (of != IntPtr.Zero)
            {
                XiphNative.op_free(of);
            }
            handle.Free();
            throw;
        }
    }

    private protected override int ReadFrames(Span<float> destination, out bool sameFormat)
    {
        int link;
        int frames;
        fixed (float* pointer = destination)
        {
            frames = XiphNative.op_read_float(of, pointer, destination.Length, &link);
        }
        sameFormat = true;
        if (frames > 0 && link != checkedLink)
        {
            // 連結されたストリームでは、つなぎ目の後ろでチャンネル数が変わることがある。その場合、書かれた内容は使えない。
            sameFormat = XiphNative.op_channel_count(of, link) == channels;
            if (!sameFormat)
            {
                return 0;
            }
            checkedLink = link;
        }
        return frames;
    }

    private protected override long TellFrames() => XiphNative.op_pcm_tell(of);

    private protected override int SeekFrames(long frame) => XiphNative.op_pcm_seek(of, frame);

    private protected override void CloseNative() => XiphNative.op_free(of);
}
