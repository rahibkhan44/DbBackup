using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using ChaCha20Poly1305 = Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305;

namespace DbBackup;

/// <summary>
/// Password encryption in the age format (https://age-encryption.org/v1).
/// It is a public standard, so a backup can also be opened with the free "age" tool, without DbBackup.
/// </summary>
internal static class AgeFormat
{
    public const int ChunkSize = 64 * 1024;
    private const int TagSize = 16;
    private const int WorkFactor = 18; // The same as the age tool: about a second and 256 MB for every password guess.
    private const int MaxWorkFactor = 20;
    private const string Version = "age-encryption.org/v1";

    /// <summary>Size of the encrypted file, without the header.</summary>
    private static long PayloadSize(long plainSize) => 16 + plainSize + TagSize * Math.Max(1, (plainSize + ChunkSize - 1) / ChunkSize);

    /// <summary>Yields the encrypted file piece by piece, so a big backup never has to fit in memory.</summary>
    /// <param name="input">The file to encrypt.</param>
    /// <param name="password">The password.</param>
    /// <param name="totalSize">Size of the whole encrypted file.</param>
    public static IEnumerable<byte[]> Encrypt(Stream input, string password, out long totalSize)
    {
        var fileKey = RandomBytes(16);
        var salt = RandomBytes(16);
        var wrappedKey = Crypt(true, PasswordKey(password, salt, WorkFactor), new byte[12], fileKey, fileKey.Length);
        var unsigned = $"{Version}\n-> scrypt {ToText(salt)} {WorkFactor}\n{ToText(wrappedKey)}\n---";
        var header = Encoding.ASCII.GetBytes($"{unsigned} {ToText(HeaderMac(fileKey, unsigned))}\n");
        var nonce = RandomBytes(16);
        totalSize = header.Length + PayloadSize(input.Length);
        return Pieces();

        IEnumerable<byte[]> Pieces()
        {
            yield return header;
            yield return nonce;
            foreach (var chunk in Chunks(input, ChunkSize, Derive(fileKey, nonce, "payload"), encrypt: true)) yield return chunk;
        }
    }

    /// <summary>Yields the original file piece by piece. Every piece is checked before it is returned.</summary>
    /// <exception cref="CloudBackupException">The password is wrong, or the file is damaged or incomplete.</exception>
    public static IEnumerable<byte[]> Decrypt(Stream input, string password)
    {
        if (ReadLine(input) != Version) throw NotOurs();
        var stanza = ReadLine(input).Split(' ');
        if (stanza.Length != 4 || stanza[0] != "->" || stanza[1] != "scrypt" || !int.TryParse(stanza[3], out var factor)) throw NotOurs();
        var (saltText, factorText) = (stanza[2], stanza[3]);
        if (factor is < 1 or > MaxWorkFactor) throw NotOurs();
        var keyText = ReadLine(input);
        var macLine = ReadLine(input);
        if (!macLine.StartsWith("--- ", StringComparison.Ordinal)) throw NotOurs();
        var (salt, wrappedKey, mac) = (FromText(saltText), FromText(keyText), FromText(macLine.Substring(4)));
        if (salt.Length != 16 || wrappedKey.Length != 32) throw NotOurs();

        byte[] fileKey;
        try
        {
            fileKey = Crypt(false, PasswordKey(password, salt, factor), new byte[12], wrappedKey, wrappedKey.Length);
        }
        catch (InvalidCipherTextException e)
        {
            throw new CloudBackupException("The password is wrong", e);
        }

        var unsigned = $"{Version}\n-> scrypt {saltText} {factorText}\n{keyText}\n---";
        if (!SameBytes(mac, HeaderMac(fileKey, unsigned))) throw Damaged();
        var nonce = new byte[16];
        if (Fill(input, nonce) != nonce.Length) throw Damaged();
        return Chunks(input, ChunkSize + TagSize, Derive(fileKey, nonce, "payload"), encrypt: false);
    }

    // Each chunk has its number and an "I am the last one" mark in its nonce.
    // So chunks cannot be swapped, and a file that was cut off is noticed.
    private static IEnumerable<byte[]> Chunks(Stream input, int size, byte[] key, bool encrypt)
    {
        var (current, next) = (new byte[size], new byte[size]);
        var length = Fill(input, current);
        for (long number = 0; ; number++)
        {
            var nextLength = length == size ? Fill(input, next) : 0;
            var isLast = nextLength == 0;
            var nonce = new byte[12];
            for (var i = 0; i < 8; i++) nonce[10 - i] = (byte)(number >> (8 * i));
            nonce[11] = isLast ? (byte)1 : (byte)0;

            byte[] output;
            try
            {
                output = Crypt(encrypt, key, nonce, current, length);
            }
            catch (InvalidCipherTextException e)
            {
                throw Damaged(e);
            }

            yield return output;
            if (isLast) yield break;
            (current, next, length) = (next, current, nextLength);
        }
    }

    private static byte[] Crypt(bool encrypt, byte[] key, byte[] nonce, byte[] input, int length)
    {
        var cipher = new ChaCha20Poly1305();
        cipher.Init(encrypt, new ParametersWithIV(new KeyParameter(key), nonce));
        var output = new byte[Math.Max(0, cipher.GetOutputSize(length))];
        var written = cipher.ProcessBytes(input, 0, length, output, 0);
        cipher.DoFinal(output, written);
        return output;
    }

    private static byte[] PasswordKey(string password, byte[] salt, int workFactor) =>
        SCrypt.Generate(Encoding.UTF8.GetBytes(password), [.. Encoding.ASCII.GetBytes($"{Version}/scrypt"), .. salt], 1 << workFactor, 8, 1, 32);

    private static byte[] Derive(byte[] key, byte[] salt, string purpose)
    {
        var generator = new HkdfBytesGenerator(new Sha256Digest());
        generator.Init(new HkdfParameters(key, salt, Encoding.ASCII.GetBytes(purpose)));
        var output = new byte[32];
        generator.GenerateBytes(output, 0, output.Length);
        return output;
    }

    private static byte[] HeaderMac(byte[] fileKey, string unsignedHeader)
    {
        using var hmac = new HMACSHA256(Derive(fileKey, [], "header"));
        return hmac.ComputeHash(Encoding.ASCII.GetBytes(unsignedHeader));
    }

    private static int Fill(Stream input, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = input.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }

        return total;
    }

    private static string ReadLine(Stream input)
    {
        var line = new StringBuilder();
        while (line.Length < 200)
        {
            var value = input.ReadByte();
            if (value == '\n') return line.ToString();
            if (value is < ' ' or > '~') break;
            line.Append((char)value);
        }

        throw NotOurs();
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return bytes;
    }

    private static bool SameBytes(byte[] a, byte[] b) => a.Length == b.Length && a.Zip(b, (x, y) => x ^ y).Aggregate(0, (sum, x) => sum | x) == 0;

    private static string ToText(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static byte[] FromText(string text)
    {
        try
        {
            return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException e)
        {
            throw NotOurs(e);
        }
    }

    private static CloudBackupException NotOurs(Exception? inner = null) => new("This file was not encrypted with a password by DbBackup or age", inner);

    private static CloudBackupException Damaged(Exception? inner = null) => new("The file is damaged, or not all of it arrived", inner);
}
