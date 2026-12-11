using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

internal static class ArtworkImagePreflight
{
    public static bool TryRead(byte[] bytes, string mime, out ArtworkImageInfo image, out string failure)
    {
        image = new ArtworkImageInfo(0, 0);
        failure = "magic_mismatch";
        var parsed = mime switch
        {
            "image/png" => ParsePng(bytes, out failure),
            "image/jpeg" => ParseJpeg(bytes, out failure),
            "image/webp" => ParseWebp(bytes, out failure),
            _ => null
        };
        if (parsed is null)
            return false;

        if (!WithinLimits(parsed.Value, out failure))
            return false;
        image = new ArtworkImageInfo(parsed.Value.Width, parsed.Value.Height);
        failure = string.Empty;
        return true;
    }

    private static (int Width, int Height)? ParsePng(byte[] bytes, out string failure)
    {
        failure = "png_header";
        if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return null;

        var offset = 8;
        var foundHeader = false;
        while (offset <= bytes.Length - 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length > int.MaxValue || offset + 12L + length > bytes.Length)
                return null;
            var type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            var data = offset + 8;
            if (type == "acTL")
            {
                failure = "animated_png";
                return null;
            }
            if (type == "IHDR")
            {
                if (foundHeader || length != 13)
                    return null;
                foundHeader = true;
                var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(data, 4));
                var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(data + 4, 4));
                if (width > int.MaxValue || height > int.MaxValue)
                    return null;
                var result = ((int)width, (int)height);
                offset += checked((int)(12 + length));
                while (offset <= bytes.Length - 12)
                {
                    var nextLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
                    if (nextLength > int.MaxValue || offset + 12L + nextLength > bytes.Length)
                        return null;
                    var nextType = Encoding.ASCII.GetString(bytes, offset + 4, 4);
                    if (nextType == "acTL")
                    {
                        failure = "animated_png";
                        return null;
                    }
                    offset += checked((int)(12 + nextLength));
                    if (nextType == "IEND")
                    {
                        if (offset != bytes.Length)
                            return null;
                        return result;
                    }
                }
                return null;
            }
            offset += checked((int)(12 + length));
        }
        return null;
    }

    private static (int Width, int Height)? ParseJpeg(byte[] bytes, out string failure)
    {
        failure = "jpeg_header";
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8
            || bytes[^2] != 0xff || bytes[^1] != 0xd9)
            return null;

        var offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset++] != 0xff)
                return null;
            while (offset < bytes.Length && bytes[offset] == 0xff)
                offset++;
            if (offset >= bytes.Length)
                return null;
            var marker = bytes[offset++];
            if (marker == 0xd9 || marker == 0xda)
                break;
            if (marker == 0xd8 || marker is >= 0xd0 and <= 0xd7)
                continue;
            if (offset + 2 > bytes.Length)
                return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
            if (length < 2 || offset + length > bytes.Length)
                return null;
            if (marker is >= 0xc0 and <= 0xc3 or >= 0xc5 and <= 0xc7 or >= 0xc9 and <= 0xcb or >= 0xcd and <= 0xcf)
            {
                if (length < 7)
                    return null;
                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5, 2));
                return (width, height);
            }
            offset += length;
        }
        return null;
    }

    private static (int Width, int Height)? ParseWebp(byte[] bytes, out string failure)
    {
        failure = "webp_header";
        if (bytes.Length < 20 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
            || !bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)) + 8 != bytes.Length)
            return null;

        var offset = 12;
        (int Width, int Height)? result = null;
        while (offset <= bytes.Length - 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            if (size > int.MaxValue || offset + 8L + size > bytes.Length)
                return null;
            var type = Encoding.ASCII.GetString(bytes, offset, 4);
            var data = offset + 8;
            if (type == "ANIM")
            {
                failure = "animated_webp";
                return null;
            }
            if (type == "VP8X")
            {
                if (size < 10)
                    return null;
                if ((bytes[data] & 0x02) != 0)
                {
                    failure = "animated_webp";
                    return null;
                }
                var width = 1 + ReadUInt24Little(bytes, data + 4);
                var height = 1 + ReadUInt24Little(bytes, data + 7);
                result = (width, height);
            }
            else if (type == "VP8 " && size >= 10 && bytes[data + 3] == 0x9d && bytes[data + 4] == 0x01 && bytes[data + 5] == 0x2a)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(data + 6, 2)) & 0x3fff;
                var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(data + 8, 2)) & 0x3fff;
                result ??= (width, height);
            }
            else if (type == "VP8L" && size >= 5 && bytes[data] == 0x2f)
            {
                var width = 1 + ((bytes[data + 1] | (bytes[data + 2] << 8)) & 0x3fff);
                var height = 1 + (((bytes[data + 2] >> 6) | (bytes[data + 3] << 2) | (bytes[data + 4] << 10)) & 0x3fff);
                result ??= (width, height);
            }
            offset += checked((int)(8 + size + (size & 1)));
        }
        return result;
    }

    private static int ReadUInt24Little(byte[] bytes, int offset) =>
        bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);

    private static bool WithinLimits((int Width, int Height) image, out string failure)
    {
        failure = string.Empty;
        if (image.Width <= 0 || image.Height <= 0 || image.Width > HuggingFaceArtworkService.MaxDimension
            || image.Height > HuggingFaceArtworkService.MaxDimension)
        {
            failure = "dimension_limit";
            return false;
        }
        try
        {
            var pixels = checked((long)image.Width * image.Height);
            var decodedBytes = checked(pixels * 4);
            if (pixels > HuggingFaceArtworkService.MaxDecodedPixels || decodedBytes > HuggingFaceArtworkService.MaxDecodedBytes)
            {
                failure = "decoded_size_limit";
                return false;
            }
            return true;
        }
        catch (OverflowException)
        {
            failure = "decoded_size_overflow";
            return false;
        }
    }
}
