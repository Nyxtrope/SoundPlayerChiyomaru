using System.Buffers.Binary;

namespace SoundPlayerChiyomaru.Core.Tags;

/// <summary>
/// Ogg Vorbis・Ogg Opus のタグ（Vorbis コメント）と長さ。最初の論理ストリームだけを見る（連結されたファイルの 2 曲目以降は読まない）。
/// </summary>
internal static class OggTags
{
    private const int PageHeaderSize = 27;

    /// <summary>識別ヘッダーとタグのパケットを探すときに読むページの数の上限。壊れたファイルで延々と読み続けないため。</summary>
    private const int MaxHeaderPages = 4096;

    /// <summary>識別ヘッダーのうち、読む先頭の大きさ（Vorbis は 30 バイト、Opus は 19 バイトまでに必要な値がある）。</summary>
    private const int IdentificationBytes = 30;

    /// <summary>
    /// 長さを求めるために、末尾から最後のページを探す範囲。たいていのページは数 KB なので小さく始め、見つからなければ広げる
    /// （1 ページは最大で約 64KB。後ろに別のストリームのページが続くこともある）。
    /// </summary>
    private static readonly int[] TailWindows = [16 << 10, 128 << 10, 1 << 20];

    public static bool Read(Stream stream, TagData data, bool wantPicture)
    {
        var packets = new PacketReader(stream);
        if (packets.Next() is not { } identificationPacket)
        {
            return false;
        }
        byte[] identification = identificationPacket.ReadBytes(Math.Min(identificationPacket.Length, IdentificationBytes));

        bool opus;
        int sampleRate;
        int preSkip = 0;
        if (identification.Length >= 19 && identification.AsSpan().StartsWith("OpusHead"u8))
        {
            opus = true;
            sampleRate = 48000;
            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(identification.AsSpan(10));
        }
        else if (identification.Length >= 30 && identification.AsSpan().StartsWith("\u0001vorbis"u8))
        {
            opus = false;
            sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(identification.AsSpan(12));
        }
        else
        {
            return false;
        }

        // タグのパケットは、埋め込みの画像（base64）で数 MB になることがある。まとめて読まずに、ファイルの上の位置で
        // パケットの中を読み、画像が要らなければ読み飛ばす（FLAC と同じ）。
        ReadOnlySpan<byte> commentMagic = opus ? "OpusTags"u8 : "\u0003vorbis"u8;
        if (packets.Next() is { } comment && comment.Length >= commentMagic.Length
            && comment.ReadBytes(commentMagic.Length).AsSpan().SequenceEqual(commentMagic))
        {
            VorbisComments.Read(comment, comment.Length, data, wantPicture, opus);
        }

        if (sampleRate > 0 && LastGranulePosition(stream, packets.Serial) is { } granule)
        {
            long frames = granule - preSkip;
            if (frames > 0)
            {
                data.Duration = TimeSpan.FromSeconds((double)frames / sampleRate);
            }
        }
        return true;
    }

    /// <summary>
    /// 末尾から、指定したストリームのページで、グラニュール位置が決まっている（-1 でない）最後のものを探す。
    /// 曲の頭のグラニュール位置が 0 でないファイル（途中から切り出したものなど）では、長さが実際より長くなる。
    /// </summary>
    private static long? LastGranulePosition(Stream stream, uint serial)
    {
        foreach (int window in TailWindows)
        {
            long start = Math.Max(0, stream.Length - window);
            stream.Position = start;
            byte[] tail = stream.ReadBytes(Math.Min(window, stream.Length - start));
            for (int i = tail.Length - PageHeaderSize; i >= 0; i--)
            {
                ReadOnlySpan<byte> header = tail.AsSpan(i);
                if (!header.StartsWith("OggS"u8) || header[4] != 0
                    || BinaryPrimitives.ReadUInt32LittleEndian(header[14..]) != serial)
                {
                    continue;
                }
                long granule = BinaryPrimitives.ReadInt64LittleEndian(header[6..]);
                if (granule >= 0)
                {
                    return granule;
                }
            }
            if (start == 0)
            {
                break;
            }
        }
        return null;
    }

    /// <summary>
    /// 最初の論理ストリームのパケットを、先頭から順に探す。ほかのストリームのページは読み飛ばす。
    /// パケットの中身は読まず、ファイルの上のどこにあるか（ページをまたぐと、ページごとに分かれる）だけを集める。
    /// </summary>
    private sealed class PacketReader(Stream stream)
    {
        private readonly Queue<PacketStream> ready = new();
        private List<(long Offset, int Length)> partial = [];
        private int pages;

        /// <summary>次のページの位置。パケットを読むとストリームの位置が動くので、自分で覚えておく。</summary>
        private long nextPage = stream.Position;

        public uint Serial { get; private set; }

        private bool HasSerial { get; set; }

        /// <returns>次のパケット。ページの数の上限までに見つからなければ null。</returns>
        public PacketStream? Next()
        {
            while (ready.Count == 0)
            {
                if (pages++ >= MaxHeaderPages || !ReadPage())
                {
                    return null;
                }
            }
            return ready.Dequeue();
        }

        private bool ReadPage()
        {
            stream.Position = nextPage;
            if (stream.Remaining() < PageHeaderSize)
            {
                return false;
            }
            byte[] header = stream.ReadBytes(PageHeaderSize);
            if (!header.AsSpan().StartsWith("OggS"u8) || header[4] != 0 || stream.Remaining() < header[26])
            {
                return false;
            }
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
            byte[] lacing = stream.ReadBytes(header[26]);
            int bodySize = 0;
            foreach (byte size in lacing)
            {
                bodySize += size;
            }
            long body = stream.Position;
            if (stream.Remaining() < bodySize)
            {
                // 途中で切れたページ。そこまでで終わったパケットだけを使う。
                return false;
            }
            nextPage = body + bodySize;

            if (!HasSerial)
            {
                Serial = serial;
                HasSerial = true;
            }
            if (serial != Serial)
            {
                return true;
            }

            long start = body;
            int length = 0;
            foreach (byte size in lacing)
            {
                length += size;

                // 255 未満の区切りでパケットが終わる。
                if (size < 255)
                {
                    partial.Add((start, length));
                    ready.Enqueue(new PacketStream(stream, partial));
                    partial = [];
                    start += length;
                    length = 0;
                }
            }
            if (length > 0)
            {
                partial.Add((start, length));
            }
            return true;
        }
    }

    /// <summary>ファイルの上で飛び飛びに置かれた 1 つのパケットを、続いた 1 つのストリームとして読む。</summary>
    private sealed class PacketStream(Stream file, List<(long Offset, int Length)> parts) : Stream
    {
        private readonly long length = parts.Sum(part => (long)part.Length);
        private long position;

        /// <summary>前に読んだ部分の番号と、その部分が始まるパケットの中の位置。項目を順に読むので、たいていは同じ部分か次の部分を読む。</summary>
        private int part;
        private long partStart;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => position;
            set => position = Math.Clamp(value, 0, length);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (position < partStart)
            {
                part = 0;
                partStart = 0;
            }
            for (; part < parts.Count; partStart += parts[part].Length, part++)
            {
                (long offset, int partLength) = parts[part];
                if (position < partStart + partLength)
                {
                    // 1 回では 1 つの部分の中だけを読む。続きは ReadExactly などが呼び直す。
                    long within = position - partStart;
                    int count = (int)Math.Min(buffer.Length, partLength - within);
                    file.Position = offset + within;
                    int read = file.Read(buffer[..count]);
                    position += read;
                    return read;
                }
            }
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            _ => length + offset,
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
