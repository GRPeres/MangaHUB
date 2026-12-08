using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MangaHub.Core.Services;

public static class MangaEmbedding
{
    public const string Model = "multilingual-minilm-l12-e8f8c211-onnx-avx2-v1";
    public const int Dimensions = 384;
    public const int BatchLimit = 100;
    public const int AutomaticBatchLimit = 8;
    public const int ImportBytes = 1024 * 1024;

    public static string? Input(string description, string category)
    {
        var synopsis = description.Trim();
        if (synopsis.Length == 0) return null;
        return $"{synopsis[..Math.Min(synopsis.Length, 3600)]}\nGenres and tags: {category.Trim()}";
    }

    public static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static byte[]? Pack(float[]? vector)
    {
        if (vector is not { Length: Dimensions } || vector.Any(value => !float.IsFinite(value))) return null;
        var norm = Math.Sqrt(vector.Sum(value => (double)value * value));
        if (norm is < .000001 or > 1000000) return null;
        var bytes = new byte[Dimensions * sizeof(float)];
        for (var i = 0; i < Dimensions; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), (float)(vector[i] / norm));
        return bytes;
    }

    public static float[]? CurrentVector(string? input, string? model, string? fingerprint, byte[]? bytes)
    {
        if (model != Model || bytes?.Length != Dimensions * sizeof(float)
            || input is null || fingerprint != Fingerprint(input)) return null;
        var vector = new float[Dimensions];
        for (var i = 0; i < vector.Length; i++)
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
        return vector;
    }
}
