using System.Runtime.InteropServices;
using NAudio.Wave;
using SoundPlayerChiyomaru.Core.Decoding;
using SoundPlayerChiyomaru.Core.Playback;
using SoundPlayerChiyomaru.Core.Playlists;
using SoundPlayerChiyomaru.Core.Tags;

namespace SoundPlayerChiyomaru.Core.Tests;

/// <summary>
/// Ogg Vorbis・Ogg Opus（xiphcodecs.dll）。試験用のファイルは TestData/ogg にある（make_ogg_fixtures.py で作った）。
/// tone.* は 440Hz・振幅 0.25 の正弦波 2 秒（Vorbis は 44.1kHz、Opus は 48kHz）。
/// </summary>
public class OggDecoderTests : TempDirectoryTest
{
    private static readonly DecoderRegistry Registry = DecoderRegistry.CreateDefault();

    internal static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", "ogg", name);

    internal static float[] ReadAll(IAudioDecoder decoder)
    {
        var samples = new List<float>();
        byte[] buffer = new byte[4096 * 4 * decoder.WaveFormat.Channels + 12];
        int read;
        while ((read = decoder.Read(buffer)) > 0)
        {
            samples.AddRange(MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, read)).ToArray());
        }
        return [.. samples];
    }

    private static float[] ReadFrames(IAudioDecoder decoder, int frames)
    {
        byte[] buffer = new byte[frames * 4 * decoder.WaveFormat.Channels];
        int total = 0;
        int read;
        while (total < buffer.Length && (read = decoder.Read(buffer.AsSpan(total))) > 0)
        {
            total += read;
        }
        return MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, total)).ToArray();
    }

    [Theory]
    [InlineData("tone.ogg", 44100, 88200)]
    [InlineData("tone.opus", 48000, 96000)]
    public void floatで_曲の長さちょうどをデコードする(string name, int rate, int frames)
    {
        using IAudioDecoder decoder = Registry.Open(Fixture(name));

        float[] samples = ReadAll(decoder);

        Assert.Equal(WaveFormatEncoding.IeeeFloat, decoder.WaveFormat.Encoding);
        Assert.Equal(rate, decoder.WaveFormat.SampleRate);
        Assert.Equal(2, decoder.WaveFormat.Channels);
        Assert.Equal(TimeSpan.FromSeconds((double)frames / rate), decoder.Duration);
        Assert.Equal(frames * 2, samples.Length);

        // 非可逆なので値は一致しないが、振幅 0.25 の正弦波の RMS（0.177）に近い。
        double rms = Math.Sqrt(samples.Skip(rate / 10 * 2).Average(x => (double)x * x));
        Assert.InRange(rms, 0.16, 0.19);
    }

    [Fact]
    public void 拡張子ではなく中身で_VorbisかOpusかを見分ける()
    {
        string disguised = At("opus-inside.ogg");
        File.Copy(Fixture("tone.opus"), disguised);

        using IAudioDecoder decoder = Registry.Open(disguised);

        Assert.Equal(48000, decoder.WaveFormat.SampleRate);
    }

    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    public void 絵文字や日本語を含むパスでも開ける(string name)
    {
        string path = At($"🎵 曲 한국 {name}");
        File.Copy(Fixture(name), path);

        using IAudioDecoder decoder = Registry.Open(path);

        Assert.NotEmpty(ReadFrames(decoder, 100));
    }

    [Fact]
    public void Vorbisのシークは_通しでデコードしたときと値まで一致する()
    {
        float[] full;
        using (IAudioDecoder decoder = Registry.Open(Fixture("tone.ogg")))
        {
            full = ReadAll(decoder);
        }

        using IAudioDecoder seeking = Registry.Open(Fixture("tone.ogg"));
        foreach (int frame in new[] { 44100, 100, 0, 88000 })
        {
            seeking.Position = TimeSpan.FromSeconds(frame / 44100.0);
            float[] part = ReadFrames(seeking, 100);

            Assert.Equal(full.AsSpan(frame * 2, part.Length).ToArray(), part);
        }
    }

    [Fact]
    public void Opusのシークは_位置が正確で_少し後からは通しでデコードしたときとほぼ一致する()
    {
        float[] full;
        using (IAudioDecoder decoder = Registry.Open(Fixture("tone.opus")))
        {
            full = ReadAll(decoder);
        }

        using IAudioDecoder seeking = Registry.Open(Fixture("tone.opus"));
        seeking.Position = TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(1), seeking.Position);
        float[] part = ReadFrames(seeking, 9600);

        // シークした直後は、デコーダーの状態の違いで少しずれる（Opus の性質）。100ms 後には小さくなっている。
        float worst = 0;
        for (int i = 4800 * 2; i < part.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(part[i] - full[48000 * 2 + i]));
        }
        Assert.InRange(worst, 0, 0.01f);
    }

    /// <summary>opusfile は終わりちょうどへのシークを範囲外として断るので、Opus でも確かめる。</summary>
    [Theory]
    [InlineData("tone.ogg", 10.0)]
    [InlineData("tone.opus", 10.0)]
    [InlineData("tone.ogg", 2.0)]
    [InlineData("tone.opus", 2.0)]
    [InlineData("tone.opus", 1.99999)]
    public void 曲の長さ以上へのシークは_終わりに丸め_そこから戻れる(string name, double seconds)
    {
        using IAudioDecoder decoder = Registry.Open(Fixture(name));

        decoder.Position = TimeSpan.FromSeconds(seconds);

        Assert.Equal(decoder.Duration, decoder.Position);
        Assert.Empty(ReadFrames(decoder, 100));

        decoder.Position = TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(1), decoder.Position);
        Assert.Equal(100 * 2, ReadFrames(decoder, 100).Length);
    }

    /// <summary>
    /// 読み出しの途中で失敗するストリーム（ネットワークの切断など）。libvorbisfile は読み出しの失敗をファイルの終わりと区別しないので、
    /// 曲が途中で終わったことにせず、例外として伝わることを確かめる。
    /// </summary>
    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    public void 読み出しが途中で失敗したら_曲の終わりではなく例外になる(string name)
    {
        byte[] bytes = File.ReadAllBytes(Fixture(name));
        var stream = new FailingStream(bytes, failAfter: bytes.Length * 2 / 3);
        using IAudioDecoder decoder = name.EndsWith(".opus", StringComparison.Ordinal)
            ? OpusFileDecoder.Open(stream)
            : VorbisFileDecoder.Open(stream);
        stream.Armed = true;

        var exception = Assert.Throws<IOException>(() => ReadAll(decoder));
        Assert.IsType<IOException>(exception.InnerException);
    }

    /// <summary><see cref="Armed"/> にすると、<c>failAfter</c> バイト目より後ろを読もうとしたときに IOException を投げる。</summary>
    private sealed class FailingStream(byte[] bytes, int failAfter) : MemoryStream(bytes, writable: false)
    {
        public bool Armed { get; set; }

        // MemoryStream を継承すると、Span を受け取る Read もこちらを通る。
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Armed && Position + count > failAfter)
            {
                throw new IOException("切断された");
            }
            return base.Read(buffer, offset, count);
        }
    }

    /// <summary>
    /// channels.* は 6ch で、Vorbis の並び（左前・中央・右前・左後・右後・LFE）に 400/600/800/1000/1200/80Hz を入れてある。
    /// WAVE の並び（左前・右前・中央・LFE・左後・右後）に並べ替えられていれば、400/800/600/80/1000/1200Hz の順になる。
    /// </summary>
    [Theory]
    [InlineData("channels.ogg")]
    [InlineData("channels.opus")]
    public void 多チャンネルは_WAVEの並びに並べ替える(string name)
    {
        using IAudioDecoder decoder = Registry.Open(Fixture(name));
        float[] samples = ReadAll(decoder);
        int channels = decoder.WaveFormat.Channels;
        int rate = decoder.WaveFormat.SampleRate;
        double[] candidates = [80, 400, 600, 800, 1000, 1200];

        double[] dominant = new double[channels];
        for (int c = 0; c < channels; c++)
        {
            double[] channel = [.. Enumerable.Range(rate / 10, rate / 2).Select(i => (double)samples[i * channels + c])];
            dominant[c] = candidates.MaxBy(f => Power(channel, f, rate));
        }

        Assert.Equal(6, channels);
        Assert.Equal([400, 800, 600, 80, 1000, 1200], dominant);
    }

    private static double Power(double[] samples, double frequency, int rate)
    {
        double re = 0;
        double im = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double angle = 2 * Math.PI * frequency * i / rate;
            re += samples[i] * Math.Cos(angle);
            im += samples[i] * Math.Sin(angle);
        }
        return re * re + im * im;
    }

    [Fact]
    public void 連結されたファイルは_同じ形式なら続けて最後までデコードする()
    {
        using IAudioDecoder decoder = Registry.Open(Fixture("chained.ogg"));

        Assert.Equal((44100 + 22050) * 2, ReadAll(decoder).Length);
        Assert.Equal(TimeSpan.FromSeconds(1.5), decoder.Duration);
    }

    [Fact]
    public void 連結されたファイルで途中から形式が変わったら_そこを曲の終わりとする()
    {
        using IAudioDecoder decoder = Registry.Open(Fixture("chained-mono.ogg"));

        Assert.Equal(44100 * 2, ReadAll(decoder).Length);
        Assert.Equal(TimeSpan.FromSeconds(1), decoder.Duration);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    [InlineData(4096)]
    public void OggでもVorbisでもOpusでもないファイルは_開けないという例外になる(int size)
    {
        string path = At("garbage.ogg");
        File.WriteAllBytes(path, [.. Enumerable.Range(0, size).Select(i => (byte)(i * 7))]);

        Assert.Throws<AudioDecodeException>(() => Registry.Open(path));
    }

    /// <summary>最後のページの途中で切る。それより前のページの音声は読める。</summary>
    [Theory]
    [InlineData("tone.ogg", 88200)]
    [InlineData("tone.opus", 96000)]
    public void 途中で切れたファイルも_読めるところまでデコードして終わる(string name, int frames)
    {
        byte[] bytes = File.ReadAllBytes(Fixture(name));
        string path = At("truncated-" + name);
        File.WriteAllBytes(path, bytes[..^500]);

        using IAudioDecoder decoder = Registry.Open(path);

        Assert.InRange(ReadAll(decoder).Length, frames, frames * 2 - 1);
    }

    /// <summary>ヘッダーの後の、最初の音声のページの途中で切る。長さが分からないので、ライブラリが開くのを断る。</summary>
    [Theory]
    [InlineData("tone.ogg", 6000)]
    [InlineData("tone.opus", 10000)]
    public void 音声のページが1つも揃っていないファイルは_開けないという例外になる(string name, int length)
    {
        string path = At("headers-only-" + name);
        File.WriteAllBytes(path, File.ReadAllBytes(Fixture(name))[..length]);

        Assert.Throws<AudioDecodeException>(() => Registry.Open(path));
    }

    /// <summary>途中で切れたファイルと、一部を書き換えたファイル。先頭（ヘッダー）と末尾の近くを重点的に壊す。</summary>
    internal static IEnumerable<byte[]> Broken(byte[] original, string name)
    {
        var random = new Random(name.GetHashCode(StringComparison.Ordinal));
        for (int length = 0; length < original.Length; length += length < 300 ? 1 : 1 + random.Next(original.Length / 100))
        {
            yield return original[..length];
        }
        for (int i = 0; i < 300; i++)
        {
            byte[] bytes = (byte[])original.Clone();
            int changes = 1 + random.Next(4);
            for (int j = 0; j < changes; j++)
            {
                int position = random.Next(3) switch
                {
                    0 => random.Next(Math.Min(400, bytes.Length)),
                    1 => bytes.Length - 1 - random.Next(Math.Min(400, bytes.Length)),
                    _ => random.Next(bytes.Length),
                };
                bytes[position] = (byte)random.Next(256);
            }
            yield return bytes;
        }
    }

    /// <summary>
    /// デコードはネイティブのライブラリが行う。壊れたファイルでプロセスごと落ちないこと、決まった例外だけで失敗することを確かめる。
    /// ヘッダーのページには CRC があるので、書き換えた多くはライブラリが捨てる（データの欠けとして飛ばす）。
    /// </summary>
    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    [InlineData("channels.opus")]
    [InlineData("chained-mono.ogg")]
    public void 壊したファイルをデコードしても_開けないか読めないという例外になるだけ(string name)
    {
        string path = At("broken" + Path.GetExtension(name));
        var random = new Random(1);
        int opened = 0;

        foreach (byte[] bytes in Broken(File.ReadAllBytes(Fixture(name)), name))
        {
            File.WriteAllBytes(path, bytes);
            IAudioDecoder decoder;
            try
            {
                decoder = Registry.Open(path);
            }
            catch (AudioDecodeException)
            {
                continue;
            }

            opened++;
            using (decoder)
            {
                try
                {
                    ReadAll(decoder);
                    decoder.Position = TimeSpan.FromSeconds(random.NextDouble() * decoder.Duration.TotalSeconds);
                    ReadFrames(decoder, 1000);
                }
                catch (IOException)
                {
                }
            }
        }

        // 末尾だけが切れたものや、音声のページを書き換えたものは開ける。開けたものも、デコードまで通している。
        Assert.InRange(opened, 50, int.MaxValue);
    }

    [Fact]
    public void 閉じた後にもう一度閉じても_何も起きない()
    {
        IAudioDecoder decoder = Registry.Open(Fixture("tone.opus"));
        decoder.Dispose();
        decoder.Dispose();
    }

    [Fact]
    public void Oggの拡張子が_対応する形式に含まれる()
    {
        Assert.Contains(".ogg", Registry.SupportedExtensions);
        Assert.Contains(".oga", Registry.SupportedExtensions);
        Assert.Contains(".opus", Registry.SupportedExtensions);
    }
}

public class OggTagTests : TempDirectoryTest
{
    private readonly TagReader reader = new(tryShiftJis: false);

    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    public void Vorbisコメントから曲の情報と長さを読む(string name)
    {
        TrackInfo? info = reader.Read(OggDecoderTests.Fixture(name));

        Assert.NotNull(info);
        Assert.Equal("テストの曲", info.Title);
        Assert.Equal("一人目; 二人目", info.Artist);
        Assert.Equal("アルバム", info.Album);
        Assert.Equal("アルバムの歌手", info.AlbumArtist);
        Assert.Equal(3u, info.TrackNumber);
        Assert.Equal(TimeSpan.FromSeconds(2), info.Duration);
    }

    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    [InlineData("channels.opus")]
    [InlineData("bigtag.opus")]
    public void 既存のタグのライブラリと同じ結果になる(string name)
    {
        string path = OggDecoderTests.Fixture(name);
        using TagLib.File expected = TagLib.File.Create(path);
        TrackInfo? info = reader.Read(path);

        Assert.NotNull(info);
        Assert.Equal(expected.Tag.Title, info.Title);
        Assert.Equal(expected.Tag.Album, info.Album);
        // 長さは TagLib# とは比べず、デコーダーと比べる。TagLib# は Opus の曲の頭の捨て分を二重に引くので、6.5ms ほど短く出る。
        using IAudioDecoder decoder = DecoderRegistry.CreateDefault().Open(path);
        Assert.Equal(decoder.Duration.TotalSeconds, info.Duration!.Value.TotalSeconds, 3);
    }

    [Fact]
    public void Vorbisの_ReplayGainと埋め込みの画像を読む()
    {
        string path = OggDecoderTests.Fixture("tone.ogg");

        ReplayGainTags? gain = reader.ReadReplayGain(path);
        byte[]? picture = reader.ReadArtwork(path);

        Assert.Equal(new ReplayGainTags(-6.5, 0.5, null, null), gain);
        Assert.NotNull(picture);
        Assert.Equal(0x89, picture[0]);
        Assert.Equal("PNG"u8.ToArray(), picture[1..4]);
    }

    [Fact]
    public void Opusの_R128の値をReplayGainの基準に換算し_REPLAYGAINの項目は使わない()
    {
        // R128_TRACK_GAIN=-2560（-10dB）、R128_ALBUM_GAIN=256（+1dB）。ReplayGain の基準に合わせて 5dB を足す。
        ReplayGainTags? gain = reader.ReadReplayGain(OggDecoderTests.Fixture("tone.opus"));

        Assert.Equal(new ReplayGainTags(-5.0, null, 6.0, null), gain);
    }

    [Fact]
    public void 複数のページにまたがるタグも_最後まで読む()
    {
        string path = OggDecoderTests.Fixture("bigtag.opus");

        TrackInfo? info = reader.Read(path);
        byte[]? picture = reader.ReadArtwork(path);

        Assert.Equal("前", info!.Title);
        Assert.Equal("後", info.Artist);
        Assert.NotNull(picture);
        Assert.Equal(256 * 280, picture.Length);
        Assert.Equal(255, picture[255]);
    }

    [Fact]
    public void 画像が要らないときは_タグの中の画像を読まずに飛ばす()
    {
        // bigtag.opus のタグには、base64 で約 93KB の画像がある。その後ろのアーティストは読める。
        using var stream = new CountingStream(File.OpenRead(OggDecoderTests.Fixture("bigtag.opus")));
        var data = new TagData();

        Assert.True(OggTags.Read(stream, data, wantPicture: false));

        Assert.Equal("前", data.Title);
        Assert.Equal("後", data.Artist);
        Assert.Null(data.Picture);
        // 読むのは、ページの見出しと画像以外のコメント、長さを求めるための末尾の 16KB だけ。
        Assert.InRange(stream.BytesRead, 1, 20 << 10);
    }

    /// <summary>読んだバイト数を数える。</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// 識別ヘッダーが、読む先頭（30 バイト）より長いファイル。後ろの版の Opus のヘッダーは、末尾に余分なバイトを持ちうる。
    /// ページは手で組む（タグの読み取りは CRC を確かめない）。
    /// </summary>
    [Fact]
    public void 識別ヘッダーが長くても_次のページのタグを読む()
    {
        byte[] head = [.. "OpusHead"u8, 1, 2, 0x38, 0x01, 0x80, 0xBB, 0, 0, 0, 0, 0, .. new byte[40]];
        byte[] tags = [.. "OpusTags"u8, 0, 0, 0, 0, 1, 0, 0, 0, 11, 0, 0, 0, .. "TITLE=Hello"u8];
        string path = At("long-head.opus");
        File.WriteAllBytes(path, [.. Page(head, 0, 2), .. Page(tags, 1, 0)]);

        TrackInfo? info = reader.Read(path);

        Assert.NotNull(info);
        Assert.Equal("Hello", info.Title);
    }

    private static byte[] Page(byte[] packet, uint sequence, byte flags)
    {
        byte[] header = new byte[27];
        "OggS"u8.CopyTo(header);
        header[5] = flags;
        BitConverter.TryWriteBytes(header.AsSpan(14), 0x1234u);
        BitConverter.TryWriteBytes(header.AsSpan(18), sequence);
        header[26] = 1;
        return [.. header, (byte)packet.Length, .. packet];
    }

    [Theory]
    [InlineData("tone.ogg")]
    [InlineData("tone.opus")]
    [InlineData("bigtag.opus")]
    public void 壊したファイルを読ませても_例外を出さず_すぐに返る(string name)
    {
        byte[] original = File.ReadAllBytes(OggDecoderTests.Fixture(name));
        string path = At("broken" + Path.GetExtension(name));
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int variants = 0;

        foreach (byte[] bytes in OggDecoderTests.Broken(original, name))
        {
            File.WriteAllBytes(path, bytes);
            reader.Read(path);
            reader.ReadReplayGain(path);
            reader.ReadArtwork(path);
            variants++;
        }

        // 壊れた大きさの値を信じて巨大な領域を確保していないこと（1 回の読み取りあたり、ファイルの大きさの数倍まで）。
        long perRead = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / (variants * 3);
        Assert.InRange(perRead, 0, original.Length * 4L);
    }
}
