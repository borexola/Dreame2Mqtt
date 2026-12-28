using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Dreame2Mqtt.Cloud;

/// <summary>
/// Remembers the MQTT password of each robot from its first login, so that
/// nothing else on the network can pose as the robot later. Only a salted hash
/// is kept, one file per robot in the data folder.
/// </summary>
internal sealed class CloudPasswords(string directory, ILogger log)
{
    private const int Iterations = 100_000;
    private readonly Dictionary<string, (byte[] Salt, byte[] Hash)> _known = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    public string PathFor(string did) => Path.Combine(directory, $"cloud-login-{did}.json");

    /// <summary>Returns null when the password is the robot's, or why it is not accepted.</summary>
    public string? Check(string did, string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return "it gave no password";
        }

        lock (_sync)
        {
            if (!_known.TryGetValue(did, out var known))
            {
                try
                {
                    if (Read(did) is { } stored)
                    {
                        _known[did] = known = stored;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
                                               or InvalidOperationException)
                {
                    // Closed, not open: a damaged file must not let a stranger in.
                    return $"the robot's stored password cannot be read ({ex.Message}). {HowToReset(did)}";
                }
            }

            if (known.Hash is not null)
            {
                return CryptographicOperations.FixedTimeEquals(Hash(password, known.Salt), known.Hash)
                    ? null
                    : $"its password is not the one this robot used before. If the robot was reset or paired again: {HowToReset(did)}";
            }

            var salt = RandomNumberGenerator.GetBytes(16);
            _known[did] = (salt, Hash(password, salt));
            Write(did, salt, _known[did].Hash);
            log.LogInformation("Robot {Did}: first login; from now on only this password is accepted for it", did);
            return null;
        }
    }

    /// <summary>Forgets a robot's password, so that its next login sets it anew.</summary>
    public void Forget(string did)
    {
        lock (_sync)
        {
            _known.Remove(did);
            try
            {
                File.Delete(PathFor(did));
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException)
            {
                // Nothing stored yet.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Cannot delete {Path}: {Message}", PathFor(did), ex.Message);
            }
        }
    }

    private string HowToReset(string did) =>
        $"set reset_password to true for the robot, restart the bridge, and take it out again; or delete {PathFor(did)} and restart";

    private static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    private (byte[], byte[])? Read(string did)
    {
        var path = PathFor(did);
        if (!File.Exists(path))
        {
            return null;
        }

        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        var salt = Convert.FromBase64String(CloudMessages.Text(root?["salt"]) ?? "");
        var hash = Convert.FromBase64String(CloudMessages.Text(root?["hash"]) ?? "");
        return hash.Length == 32 && salt.Length > 0 ? (salt, hash) : throw new FormatException("the file is damaged");
    }

    private void Write(string did, byte[] salt, byte[] hash)
    {
        var path = PathFor(did);
        try
        {
            Directory.CreateDirectory(directory);
            var temp = path + ".tmp";
            File.Delete(temp);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var writer = new StreamWriter(temp, options))
            {
                writer.Write(new JsonObject
                {
                    ["salt"] = Convert.ToBase64String(salt),
                    ["hash"] = Convert.ToBase64String(hash),
                }.ToJsonString());
            }

            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot write {Path}: {Message}. The robot's password is only remembered until the bridge stops", path, ex.Message);
        }
    }
}
