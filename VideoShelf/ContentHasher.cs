using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace VideoShelf;

/// <summary>
/// ファイルの「内容キー」を作る。
/// 動画は大きく NAS 越しに全体を読むと遅いので、サイズ＋先頭・中央・末尾 各64KB の SHA-256 を使う。
/// パスやファイル名を含まないため、コピー・移動・リネームしても同じキーになる。
/// </summary>
public static class ContentHasher
{
    const int Chunk = 64 * 1024;

    public static string Compute(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.RandomAccess);
        long size = fs.Length;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> sizeBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(sizeBytes, size);
        hash.AppendData(sizeBytes);

        var buffer = new byte[Chunk];
        if (size <= Chunk * 3L)
        {
            int n;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, n);
        }
        else
        {
            foreach (var offset in new[] { 0L, size / 2 - Chunk / 2, size - Chunk })
            {
                fs.Position = offset;
                fs.ReadExactly(buffer, 0, Chunk);
                hash.AppendData(buffer, 0, Chunk);
            }
        }

        // 128bit 分（32文字）あれば衝突は実質起きない
        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }
}
