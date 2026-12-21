using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace iLearn.Security;

public sealed class FileSecretStore : ISecretStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileSecretStore(string filePath)
    {
        _filePath = filePath;
    }

    public async Task<string?> ReadSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var data = await ReadAllAsync(cancellationToken);
            if (!data.TryGetValue(key, out var encoded))
                return null;

            return DecodeSecret(encoded);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSecretAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var data = await ReadAllAsync(cancellationToken);
            data[key] = EncodeSecret(value);
            await WriteAllAsync(data, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var data = await ReadAllAsync(cancellationToken);
            data.Remove(key);
            await WriteAllAsync(data, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return new Dictionary<string, string>();

        try
        {
            await using var stream = File.OpenRead(_filePath);
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream, cancellationToken: cancellationToken)
                ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            BackupCorruptFile();
            return new Dictionary<string, string>();
        }
        catch (IOException)
        {
            return new Dictionary<string, string>();
        }
        catch (UnauthorizedAccessException)
        {
            return new Dictionary<string, string>();
        }
    }

    private async Task WriteAllAsync(Dictionary<string, string> data, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, data, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private void BackupCorruptFile()
    {
        try
        {
            var backupPath = _filePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".json";
            File.Move(_filePath, backupPath);
        }
        catch (Exception)
        {
            // A damaged secret file must not prevent the application from starting.
        }
    }

    private static string EncodeSecret(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var protectedBytes = ProtectedData.Protect(
                    bytes,
                    optionalEntropy: null,
                    scope: DataProtectionScope.CurrentUser);
                return "dpapi:" + Convert.ToBase64String(protectedBytes);
            }
            catch (CryptographicException)
            {
                // Fall back to the portable format if DPAPI is unavailable.
            }
        }

        return "base64:" + Convert.ToBase64String(bytes);
    }

    private static string? DecodeSecret(string encoded)
    {
        try
        {
            if (encoded.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                    return null;

                var protectedBytes = Convert.FromBase64String(encoded["dpapi:".Length..]);
                var bytes = ProtectedData.Unprotect(
                    protectedBytes,
                    optionalEntropy: null,
                    scope: DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }

            var base64 = encoded.StartsWith("base64:", StringComparison.Ordinal)
                ? encoded["base64:".Length..]
                : encoded;
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
