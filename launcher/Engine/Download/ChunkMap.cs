using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Dnf90.Launcher;

internal sealed record ChunkReceipt(string BlobSha256, long BlobLength, int ChunkSize, int[] Completed);
[JsonSerializable(typeof(ChunkReceipt))]
internal partial class ChunkJson : JsonSerializerContext { }

// Read, verify and mutate only while the facade holds the same exclusive .lock as .part.
internal sealed class ChunkMap(string partial, string hash, long size, IEnumerable<int> completed)
{
    internal const int BlockSize = 4 * 1024 * 1024;
    internal const long Threshold = 8L * 1024 * 1024;
    private readonly object gate = new();
    private readonly HashSet<int> done = new(completed);
    internal string Partial { get; } = partial;
    internal string Hash { get; } = hash;
    internal long Size { get; } = size;
    internal int Count => checked((int)((Size + BlockSize - 1) / BlockSize));
    internal long Length(int index) => Math.Min(BlockSize, Size - (long)index * BlockSize);
    internal int[] Missing() { lock (gate) return Enumerable.Range(0, Count).Where(i => !done.Contains(i)).ToArray(); }
    internal long CompletedBytes { get { lock (gate) return done.Sum(Length); } }
    internal long Prefix { get { lock (gate) { var i = 0; while (done.Contains(i)) i++; return Math.Min(Size, (long)i * BlockSize); } } }
    internal static ChunkMap? Load(string partial, string hash, long size)
    {
        SafeFiles.NoLinks(partial); SafeFiles.NoLinks(partial + ".chunks");
        if (!File.Exists(partial + ".chunks")) return null;
        try {
            if (new FileInfo(partial + ".chunks").Length > 128 * 1024) throw new InvalidDataException();
            var data = JsonSerializer.Deserialize(File.ReadAllBytes(partial + ".chunks"), ChunkJson.Default.ChunkReceipt);
            var count = (size + BlockSize - 1) / BlockSize;
            if (data is null || data.BlobSha256 != hash.ToLowerInvariant() || data.BlobLength != size || data.ChunkSize != BlockSize ||
                data.Completed is null || data.Completed.Length > count || data.Completed.Distinct().Count() != data.Completed.Length ||
                data.Completed.Any(i => i < 0 || i >= count) || !File.Exists(partial) || new FileInfo(partial).Length != size)
                throw new InvalidDataException();
            return new(partial, hash, size, data.Completed);
        } catch (Exception error) when (error is JsonException or InvalidDataException) {
            Delete(partial); return null;
        }
    }
    internal static void Delete(string partial)
    {
        SafeFiles.NoLinks(partial); SafeFiles.NoLinks(partial + ".chunks");
        File.Delete(partial); File.Delete(partial + ".chunks");
    }
    internal void Save()
    {
        SafeFiles.Atomic(Partial + ".chunks", JsonSerializer.SerializeToUtf8Bytes(
            new ChunkReceipt(Hash.ToLowerInvariant(), Size, BlockSize, done.Order().ToArray()), ChunkJson.Default.ChunkReceipt));
    }
    internal void Complete(int index, SafeFileHandle handle)
    {
        // Durable bytes precede the short read/merge/atomic-publish critical section.
        RandomAccess.FlushToDisk(handle);
        lock (gate) { done.Add(index); Save(); }
    }
    internal void ToPrefix()
    {
        SafeFiles.NoLinks(Partial); SafeFiles.NoLinks(Partial + ".chunks");
        // Called only after all chunk writers have been cancelled and joined and their handle closed.
        using (var file = new FileStream(Partial, FileMode.Open, FileAccess.Write, FileShare.None)) {
            file.SetLength(Prefix); file.Flush(true);
        }
        File.Delete(Partial + ".chunks");
    }
}
