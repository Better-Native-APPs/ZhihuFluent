using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace ZhihuKernel.Core.Signing;

/// <summary>Managed implementation of Zhihu's 101_3_3.0 / 2.0 request signature.</summary>
public sealed class ZhihuZse96Signer
{
    public const string Zse93 = "101_3_3.0";
    private const string Alphabet = "6fpLRqJO8M/c3jnYxFkUVC4ZIG12SiH=5v0mXDazWBTsuw7QetbKdoPyAl+hN9rgE";
    private static readonly byte[] Key16 = Encoding.ASCII.GetBytes("059053f7d15e01d7");
    private static readonly uint[] ZK =
    [
        1170614578u, 1024848638u, 1413669199u, 3951632832u, 3528873006u, 2921909214u, 4151847688u, 3997739139u,
        1933479194u, 3323781115u, 3888513386u, 460404854u, 3747539722u, 2403641034u, 2615871395u, 2119585428u,
        2265697227u, 2035090028u, 2773447226u, 4289380121u, 4217216195u, 2200601443u, 3051914490u, 1579901135u,
        1321810770u, 456816404u, 2903323407u, 4065664991u, 330002838u, 3506006750u, 363569021u, 2347096187u
    ];
    private static readonly byte[] ZB =
    [
        20, 223, 245, 7, 248, 2, 194, 209, 87, 6, 227, 253, 240, 128, 222, 91, 237, 9, 125, 157, 230,
        93, 252, 205, 90, 79, 144, 199, 159, 197, 186, 167, 39, 37, 156, 198, 38, 42, 43, 168, 217,
        153, 15, 103, 80, 189, 71, 191, 97, 84, 247, 95, 36, 69, 14, 35, 12, 171, 28, 114, 178, 148,
        86, 182, 32, 83, 158, 109, 22, 255, 94, 238, 151, 85, 77, 124, 254, 18, 4, 26, 123, 176, 232,
        193, 131, 172, 143, 142, 150, 30, 10, 146, 162, 62, 224, 218, 196, 229, 1, 192, 213, 27, 110,
        56, 231, 180, 138, 107, 242, 187, 54, 120, 19, 44, 117, 228, 215, 203, 53, 239, 251, 127, 81,
        11, 133, 96, 204, 132, 41, 115, 73, 55, 249, 147, 102, 48, 122, 145, 106, 118, 74, 190, 29, 16,
        174, 5, 177, 129, 63, 113, 99, 31, 161, 76, 246, 34, 211, 13, 60, 68, 207, 160, 65, 111, 82,
        165, 67, 169, 225, 57, 112, 244, 155, 51, 236, 200, 233, 58, 61, 47, 100, 137, 185, 64, 17, 70,
        234, 163, 219, 108, 170, 166, 59, 149, 52, 105, 24, 212, 78, 173, 45, 0, 116, 226, 119, 136,
        206, 135, 175, 195, 25, 92, 121, 208, 126, 139, 3, 75, 141, 21, 130, 98, 241, 40, 154, 66, 184,
        49, 181, 46, 243, 88, 101, 183, 8, 23, 72, 188, 104, 179, 210, 134, 250, 201, 164, 89, 216,
        202, 220, 50, 221, 152, 140, 33, 235, 214
    ];

    public string SignUrl(string url, string dc0, string? body = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var uri = new Uri(new Uri("https://www.zhihu.com"), url);
        var source = $"{Zse93}+{uri.PathAndQuery}+{dc0}";
        if (body is not null)
            source += "+" + body;
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        return "2.0_" + Encrypt(digest);
    }

    public string EncryptPayload(string text) => Encrypt(text);

    private static string Encrypt(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // encodeURIComponent also preserves these characters beyond RFC 3986's unreserved set.
        var escaped = Uri.EscapeDataString(text)
            .Replace("%21", "!", StringComparison.Ordinal)
            .Replace("%27", "'", StringComparison.Ordinal)
            .Replace("%28", "(", StringComparison.Ordinal)
            .Replace("%29", ")", StringComparison.Ordinal)
            .Replace("%2A", "*", StringComparison.Ordinal);
        var input = Encoding.ASCII.GetBytes(escaped);
        var padding = 16 - (input.Length + 2) % 16;
        var plain = new byte[input.Length + 2 + padding];
        plain[0] = 210;
        input.CopyTo(plain, 2);
        plain.AsSpan(input.Length + 2).Fill((byte)padding);
        var cipher = new byte[plain.Length];
        Span<byte> mixed = stackalloc byte[16];
        for (var offset = 0; offset < plain.Length; offset += 16)
        {
            for (var i = 0; i < 16; i++)
                mixed[i] = (byte)(plain[offset + i] ^ (offset == 0 ? Key16[i] ^ 42 : cipher[offset - 16 + i]));
            EncryptBlock(mixed, cipher.AsSpan(offset, 16));
        }

        if (cipher.Length % 3 != 0)
            Array.Resize(ref cipher, cipher.Length + 3 - cipher.Length % 3);

        var output = new StringBuilder(cipher.Length / 3 * 4);
        var index = 0;
        for (var p = cipher.Length - 1; p >= 0; p -= 3)
        {
            uint value = 0;
            for (var j = 0; j < 3; j++, index++)
                value |= (uint)(cipher[p - j] ^ ((58u >> (8 * (index % 4))) & 255)) << (8 * j);
            for (var j = 0; j < 4; j++)
                output.Append(Alphabet[(int)((value >> (6 * j)) & 63)]);
        }
        return output.ToString();
    }

    private static void EncryptBlock(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<uint> words = stackalloc uint[36];
        for (var i = 0; i < 4; i++)
            words[i] = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(i * 4, 4));
        for (var i = 0; i < 32; i++)
        {
            var value = words[i + 1] ^ words[i + 2] ^ words[i + 3] ^ ZK[i];
            var substituted = ((uint)ZB[(int)(value >> 24)] << 24)
                | ((uint)ZB[(int)((value >> 16) & 255)] << 16)
                | ((uint)ZB[(int)((value >> 8) & 255)] << 8) | ZB[(int)(value & 255)];
            words[i + 4] = words[i] ^ substituted ^ BitOperations.RotateLeft(substituted, 2)
                ^ BitOperations.RotateLeft(substituted, 10) ^ BitOperations.RotateLeft(substituted, 18)
                ^ BitOperations.RotateLeft(substituted, 24);
        }
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32BigEndian(output.Slice(i * 4, 4), words[35 - i]);
    }
}
