using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace SoundPlayerChiyomaru.Core.Tags;

/// <summary>
/// Vorbis コメント（FLAC、Ogg Vorbis、Ogg Opus のタグ）と、FLAC の形式の画像（FLAC の PICTURE ブロック、Ogg の METADATA_BLOCK_PICTURE）。
/// </summary>
internal static class VorbisComments
{
    private const string PicturePrefix = "METADATA_BLOCK_PICTURE=";

    /// <summary>
    /// base64 にした画像として読む大きさの上限（<see cref="TagIo.MaxPicture"/> の画像に、種別や説明の分を足して base64 にした大きさ）。
    /// </summary>
    private static readonly long MaxEncodedPicture = (TagIo.MaxPicture + 4096L + 2) / 3 * 4 + PicturePrefix.Length;

    /// <summary>
    /// 「名前=値」の並び。同じ名前が複数あれば、アーティストは「; 」でつなぐ。
    /// 画像を文字列にして埋め込んだ巨大なコメントがあることがあるので、まとめて読まずに 1 つずつ読み、大きいものは飛ばす。
    /// </summary>
    /// <param name="opus">
    /// Ogg Opus のタグか。Opus の ReplayGain は R128_TRACK_GAIN・R128_ALBUM_GAIN で、REPLAYGAIN_* は使わない決まり（RFC 7845 5.2.1）。
    /// </param>
    public static void Read(Stream stream, long end, TagData data, bool wantPicture, bool opus)
    {
        if (end - stream.Position < 4)
        {
            return;
        }
        long vendorLength = stream.ReadUInt32LittleEndian();
        if (end - stream.Position < vendorLength + 4)
        {
            return;
        }
        stream.Skip(vendorLength);
        uint count = stream.ReadUInt32LittleEndian();

        List<string>? artists = null;
        List<string>? albumArtists = null;
        for (uint i = 0; i < count && end - stream.Position >= 4; i++)
        {
            long length = stream.ReadUInt32LittleEndian();
            long next = stream.Position + length;
            if (next > end)
            {
                break;
            }

            // 画像は、名前だけを見て、要らなければ中身を読まずに飛ばす。
            if (IsPicture(stream, length))
            {
                if (wantPicture && length <= MaxEncodedPicture)
                {
                    ReadEncodedPicture(stream, length - PicturePrefix.Length, data);
                }
                stream.Position = next;
                continue;
            }
            if (length > TagIo.MaxText)
            {
                stream.Position = next;
                continue;
            }

            ReadOnlySpan<byte> comment = stream.ReadBytes(length);
            int separator = comment.IndexOf((byte)'=');
            if (separator <= 0)
            {
                continue;
            }

            string name = TagText.Utf8(comment[..separator]);
            ReadOnlySpan<byte> rawValue = comment[(separator + 1)..];
            if (name.Equals("TITLE", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferTitle(TagText.Utf8(rawValue));
            }
            else if (name.Equals("ARTIST", StringComparison.OrdinalIgnoreCase))
            {
                string artist = TagText.Utf8(rawValue).Trim();
                if (artist.Length > 0)
                {
                    (artists ??= []).Add(artist);
                }
            }
            else if (name.Equals("ALBUM", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferAlbum(TagText.Utf8(rawValue));
            }
            else if (name.Equals("ALBUMARTIST", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ALBUM ARTIST", StringComparison.OrdinalIgnoreCase))
            {
                string artist = TagText.Utf8(rawValue).Trim();
                if (artist.Length > 0)
                {
                    (albumArtists ??= []).Add(artist);
                }
            }
            else if (name.Equals("TRACKNUMBER", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferTrackNumber(TagText.Utf8(rawValue));
            }
            else if (opus && name.Equals("R128_TRACK_GAIN", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferR128Gain(album: false, TagText.Utf8(rawValue));
            }
            else if (opus && name.Equals("R128_ALBUM_GAIN", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferR128Gain(album: true, TagText.Utf8(rawValue));
            }
            else if (!opus && name.StartsWith("REPLAYGAIN_", StringComparison.OrdinalIgnoreCase))
            {
                data.OfferReplayGain(name, TagText.Utf8(rawValue));
            }
        }

        if (artists is not null)
        {
            data.OfferArtist(string.Join("; ", artists));
        }
        if (albumArtists is not null)
        {
            data.OfferAlbumArtist(string.Join("; ", albumArtists));
        }
    }

    /// <summary>
    /// FLAC の形式の画像。種別、MIME の長さと文字列、説明の長さと文字列、幅・高さ・色深度・色数、画像の長さと中身。数値はビッグエンディアン。
    /// </summary>
    public static void ReadPicture(ReadOnlySpan<byte> block, TagData data)
    {
        if (block.Length < 8)
        {
            return;
        }
        int type = (int)BinaryPrimitives.ReadUInt32BigEndian(block);
        block = block[4..];

        for (int i = 0; i < 2; i++)
        {
            if (block.Length < 4)
            {
                return;
            }
            uint length = BinaryPrimitives.ReadUInt32BigEndian(block);
            if (length > block.Length - 4)
            {
                return;
            }
            block = block[(4 + (int)length)..];
        }

        if (block.Length < 20)
        {
            return;
        }
        uint imageLength = BinaryPrimitives.ReadUInt32BigEndian(block[16..]);
        block = block[20..];
        if (imageLength <= block.Length)
        {
            data.OfferPicture(type, block[..(int)imageLength].ToArray());
        }
    }

    /// <summary>
    /// 長さ <paramref name="length"/> のコメントの名前が、画像（METADATA_BLOCK_PICTURE）か。名前の分だけ読み進める。
    /// 画像でなければ、読む前の位置に戻す。
    /// </summary>
    private static bool IsPicture(Stream stream, long length)
    {
        int nameLength = PicturePrefix.Length;
        if (length <= nameLength)
        {
            return false;
        }
        long start = stream.Position;
        byte[] name = stream.ReadBytes(nameLength);
        if (Ascii.EqualsIgnoreCase(name, PicturePrefix))
        {
            return true;
        }
        stream.Position = start;
        return false;
    }

    /// <summary>base64 の文字列を、FLAC の形式の画像として読む。</summary>
    private static void ReadEncodedPicture(Stream stream, long encodedLength, TagData data)
    {
        if (encodedLength > stream.Remaining())
        {
            return;
        }
        // base64 は元の約 4/3 倍なので、ReadBytes の上限（画像の上限そのもの）より大きくなりうる。上限は呼び出し側で確かめてある。
        byte[] encoded = new byte[encodedLength];
        stream.ReadExactly(encoded);
        if (Base64.DecodeFromUtf8InPlace(encoded, out int written) == OperationStatus.Done)
        {
            ReadPicture(encoded.AsSpan(0, written), data);
        }
    }
}
