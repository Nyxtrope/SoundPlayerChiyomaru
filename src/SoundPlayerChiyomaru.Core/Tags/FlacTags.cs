using System.Buffers.Binary;

namespace SoundPlayerChiyomaru.Core.Tags;

/// <summary>FLAC のメタデータブロック（STREAMINFO、Vorbis コメント、PICTURE）。</summary>
internal static class FlacTags
{
    private const int StreamInfo = 0;
    private const int VorbisComment = 4;
    private const int Picture = 6;

    /// <summary>読むブロックの数の上限。壊れたファイルで、中身のないブロックを延々と読み続けないため。</summary>
    private const int MaxBlocks = 1024;

    public static bool Read(Stream stream, TagData data, TagText text, bool wantPicture)
    {
        // 先頭に ID3v2 を付けるソフトがある。FLAC 本来のタグを優先し、足りない項目だけを後から埋める。
        var id3 = new TagData();
        Id3v2.Read(stream, id3, text, wantPicture);

        Span<byte> header = stackalloc byte[4];
        if (stream.Remaining() < 4)
        {
            return false;
        }
        stream.ReadExactly(header);
        if (!header.SequenceEqual("fLaC"u8))
        {
            return false;
        }

        bool last = false;
        for (int i = 0; i < MaxBlocks && !last && stream.Remaining() >= 4; i++)
        {
            stream.ReadExactly(header);
            last = (header[0] & 0x80) != 0;
            int type = header[0] & 0x7F;
            int length = (header[1] << 16) | (header[2] << 8) | header[3];
            long next = stream.Position + length;
            if (next > stream.Length)
            {
                break;
            }

            if (type == StreamInfo && length >= 18)
            {
                ReadStreamInfo(stream.ReadBytes(18), data);
            }
            else if (type == VorbisComment)
            {
                VorbisComments.Read(stream, next, data, wantPicture, opus: false);
            }
            else if (type == Picture && wantPicture)
            {
                VorbisComments.ReadPicture(stream.ReadBytes(length), data);
            }
            stream.Position = next;
        }

        data.FillFrom(id3);
        return true;
    }

    private static void ReadStreamInfo(ReadOnlySpan<byte> info, TagData data)
    {
        // 10 バイト目から: サンプルレート 20 ビット、チャンネル数 3 ビット、ビット数 5 ビット、総サンプル数 36 ビット。
        int sampleRate = (info[10] << 12) | (info[11] << 4) | (info[12] >> 4);
        long samples = ((long)(info[13] & 0x0F) << 32) | BinaryPrimitives.ReadUInt32BigEndian(info[14..]);
        if (sampleRate > 0 && samples > 0)
        {
            data.Duration = TimeSpan.FromSeconds((double)samples / sampleRate);
        }
    }
}
