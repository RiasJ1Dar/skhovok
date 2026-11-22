using System.Text.Json;
using System.Text.Json.Serialization;
using Skhovok.Core.Crypto;

namespace Skhovok.Core.Repo;

/// <summary>
/// Відкритий файл <c>skhovok.config</c> у корені сховища. Секретів не містить:
/// майстер-ключ лежить у ньому лише загорнутим (зашифрованим) — під паролем і під ключем відновлення.
/// </summary>
public sealed class RepoConfig
{
    public const string CurrentFormat = "skhovok/1";

    [JsonPropertyName("format")] public string Format { get; set; } = CurrentFormat;
    [JsonPropertyName("repoId")] public string RepoId { get; set; } = "";
    [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; set; }
    [JsonPropertyName("cipher")] public string Cipher { get; set; } =
        "DSTU 7624 Kalyna-512/512 KCTR -> AES-256-CBC -> HMAC-SHA512 (encrypt-then-MAC); keys = HMAC-SHA512 XOR DSTU 7564 Kupyna-512 MAC";
    [JsonPropertyName("fileHash")] public string FileHash { get; set; } = "DSTU 7564 Kupyna-512";
    [JsonPropertyName("chunkId")] public string ChunkIdAlg { get; set; } = "HMAC-SHA256 (keyed)";
    [JsonPropertyName("argon2")] public Argon2Json Argon2 { get; set; } = new();
    [JsonPropertyName("passwordWrapped")] public string PasswordWrapped { get; set; } = "";
    [JsonPropertyName("recoveryWrapped")] public string RecoveryWrapped { get; set; } = "";
    [JsonPropertyName("keyCheck")] public string KeyCheck { get; set; } = "";

    public sealed class Argon2Json
    {
        [JsonPropertyName("memoryKiB")] public int MemoryKiB { get; set; }
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("parallelism")] public int Parallelism { get; set; }
        [JsonPropertyName("salt")] public string Salt { get; set; } = "";

        public Argon2Settings ToSettings() => new(MemoryKiB, Iterations, Parallelism, Convert.FromBase64String(Salt));
        public static Argon2Json From(Argon2Settings s) => new()
        {
            MemoryKiB = s.MemoryKiB, Iterations = s.Iterations, Parallelism = s.Parallelism, Salt = Convert.ToBase64String(s.Salt),
        };
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static RepoConfig Parse(byte[] data)
    {
        var c = JsonSerializer.Deserialize<RepoConfig>(data) ?? throw new InvalidDataException("Порожній skhovok.config.");
        if (c.Format != CurrentFormat)
            throw new InvalidDataException($"Формат сховища «{c.Format}» не підтримується цією версією програми (потрібен {CurrentFormat}).");
        return c;
    }
}
