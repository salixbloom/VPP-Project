using System.Security.Cryptography;

namespace Sim.Host;

internal static class ScenarioSnapshot
{
    private static ReadOnlySpan<byte> Magic => "SPOKVPPS"u8;
    private const int Version = 3;

    internal static void Write(string path, Action<BinaryWriter> write)
    {
        string parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, $".checkpoint-{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream file = new(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using BinaryWriter writer = new(file);
                writer.Write(Magic);
                writer.Write(Version);
                write(writer);
                writer.Flush();
                file.Position = 0;
                byte[] digest = SHA256.HashData(file);
                writer.Write(digest);
                writer.Flush();
                file.Flush(flushToDisk: true);
            }

            System.IO.File.Move(staging, path, overwrite: true);
        }
        finally
        {
            System.IO.File.Delete(staging);
        }
    }

    internal static void Read(string path, Action<BinaryReader, int> read)
    {
        using FileStream file = System.IO.File.OpenRead(path);
        using BinaryReader reader = new(file);
        long contentLength = file.Length - SHA256.HashSizeInBytes;
        if (contentLength < Magic.Length + sizeof(int))
        {
            throw new InvalidDataException("The checkpoint is truncated.");
        }

        VerifyDigest(file, contentLength);
        file.Position = 0;
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
        {
            throw new InvalidDataException("Unsupported checkpoint signature or format version.");
        }

        int version = reader.ReadInt32();
        if (version is < 1 or > Version)
        {
            throw new InvalidDataException("Unsupported checkpoint signature or format version.");
        }

        try
        {
            read(reader, version);
            if (file.Position != contentLength)
            {
                throw new InvalidDataException("The checkpoint state has an unexpected length.");
            }
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("The checkpoint state is truncated.", exception);
        }
    }

    private static void VerifyDigest(FileStream file, long remaining)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> chunk = stackalloc byte[4096];
        while (remaining > 0)
        {
            int size = (int)Math.Min(chunk.Length, remaining);
            file.ReadExactly(chunk[..size]);
            hash.AppendData(chunk[..size]);
            remaining -= size;
        }

        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        file.ReadExactly(expected);
        if (!expected.SequenceEqual(hash.GetHashAndReset()))
        {
            throw new InvalidDataException("The checkpoint checksum differs. The file is damaged or incomplete.");
        }
    }
}
