using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Core.Crypto;
using Schale.MX.NetworkProtocol;

namespace Schale_Server.Core
{
    public sealed record GatewaySessionCrypto(
        string EncryptedKey,
        string SignedKey,
        string EncryptedIV,
        string SignedIV);

    public sealed record GatewayAesCrypto(byte[] Key, byte[] Iv);

    public static class GatewaySessionCryptoBuilder
    {
        private const int MaxAesSessions = 256;
        private static readonly GatewayAesSessionStore AesSessions = new(MaxAesSessions);

        // Persist the gateway AES sessions across server restarts. A restart wipes these in-memory sessions, and a client already in session-encrypted mode keeps resuming one the server no longer knows.
        // Its requests from 50001 onward then fail to decrypt and it hangs at "Unpacking game resources". Single-account offline server, so the session keys can live in a local file.
        private static readonly object PersistLock = new();
        private static string PersistPath => Path.Combine(Config.ConfigDirectory, "gateway_aes_sessions.json");

        static GatewaySessionCryptoBuilder()
        {
            LoadPersistedSessions();
        }

        // Most-recent client-generated key/IV from a handshake (GetCryptoKeys/CheckNexon). The client uses it for in-session response decryption.
        private static volatile GatewayAesCrypto? _lastClientCrypto;

        public static GatewayAesCrypto? GetLastClientCrypto() => _lastClientCrypto;

        // History of recent handshake client cryptos (most-recent last). The in-session response-crypto sweep uses it to try clientKey from GetCryptoKeys against the one from CheckNexon.
        private static readonly object _clientHistLock = new();
        private static readonly List<GatewayAesCrypto> _clientCryptoHistory = new();

        public static IReadOnlyList<GatewayAesCrypto> GetClientCryptoCandidates()
        {
            lock (_clientHistLock)
            {
                var list = new List<GatewayAesCrypto>(_clientCryptoHistory);
                list.Reverse(); // most-recent first
                return list;
            }
        }

        public static GatewaySessionCrypto Build(string? clientKeyText, string? clientIvText)
        {
            var (clientKey, clientIv) = DecodeClientCrypto(clientKeyText, clientIvText);
            var serverKey = RandomNumberGenerator.GetBytes(16);
            var serverIv = RandomNumberGenerator.GetBytes(16);

            // The in-session key is the CLIENT's key/IV, the pair it generated and sent here. HttpGameSession encrypts every later body with GameSessionManager's own aesKey/aesIV and relays EncryptedKey/EncryptedIV back untouched as an opaque session tag in the packet header, so serverKey/serverIv are only ever the plaintext inside that tag and nothing on the wire is encrypted with them.
            RememberAes(clientKey, clientIv);

            // Sign the ciphertext, not the key inside it. GameSessionManager.VerifyAndSetAesParameters base64-decodes EncryptedKey/EncryptedIV and passes those bytes straight into HybridCryptor.VerifySignatureKeyAndIVWithRSA - it never decrypts them, it stores the blobs and relays them back on later requests - so the signature has to cover exactly what went over the wire.
            var encryptedKey = HybridCryptor.EncryptTextAES(Encoding.UTF8.GetBytes(Convert.ToBase64String(serverKey)), clientKey, clientIv);
            var encryptedIv = HybridCryptor.EncryptTextAES(Encoding.UTF8.GetBytes(Convert.ToBase64String(serverIv)), clientKey, clientIv);

            return new GatewaySessionCrypto(
                Convert.ToBase64String(encryptedKey),
                SignBase64(encryptedKey),
                Convert.ToBase64String(encryptedIv),
                SignBase64(encryptedIv));
        }

        public static (byte[] Key, byte[] Iv) DecodeClientCrypto(string? keyText, string? ivText)
        {
            if (string.IsNullOrWhiteSpace(keyText) || string.IsNullOrWhiteSpace(ivText))
                throw new WebAPIException(WebAPIErrorCode.ServerFailedToHandleRequest, "Missing client generated crypto material");

            byte[] key, iv;
            try
            {
                key = Convert.FromBase64String(keyText);
                iv = Convert.FromBase64String(ivText);
            }
            catch (FormatException ex)
            {
                throw new WebAPIException(WebAPIErrorCode.ServerFailedToHandleRequest, $"Invalid client generated crypto material: {ex.Message}");
            }

            // Two handshakes share this field with different framing. Queuing_GetCryptoKeys sends the AES key/IV as raw bytes (16/24/32 + 16) in the clear.
            // Account_CheckNexon / Queuing_GetAuthTicket instead RSA-encrypt the key+IV with the gateway PUBLIC key that ClientMetadataPatchService injects into the client (512 bytes for the RSA-4096 key pair), so they arrive as RSA ciphertext.
            // RSA-decrypt with the matching gateway private key when the bytes are not already a valid AES key/IV, and accept only a result of the right length, so a wrong-padding garbage decrypt is rejected.
            if (!IsValidAesKeyLength(key.Length) && TryRsaDecrypt(key, IsValidAesKeyLength, out var decryptedKey))
                key = decryptedKey;
            if (iv.Length != 16 && TryRsaDecrypt(iv, length => length == 16, out var decryptedIv))
                iv = decryptedIv;

            if (!IsValidAesKeyLength(key.Length) || iv.Length != 16)
                throw new WebAPIException(WebAPIErrorCode.ServerFailedToHandleRequest, "Invalid client generated crypto material length");

            return (key, iv);
        }

        private static bool IsValidAesKeyLength(int length) => length is 16 or 24 or 32;

        private static bool TryRsaDecrypt(byte[] payload, Func<int, bool> isValidLength, out byte[] result)
        {
            result = [];

            var privateKey = GetGatewayRsaPrivateKey();
            if (string.IsNullOrWhiteSpace(privateKey))
                return false;

            try
            {
                using var rsa = RSA.Create();
                if (!TryImportRsaPrivateKey(rsa, privateKey))
                    return false;

                foreach (var padding in new[]
                {
                    RSAEncryptionPadding.OaepSHA256,
                    RSAEncryptionPadding.OaepSHA1,
                    RSAEncryptionPadding.Pkcs1,
                    RSAEncryptionPadding.OaepSHA384,
                    RSAEncryptionPadding.OaepSHA512,
                })
                {
                    try
                    {
                        var decrypted = rsa.Decrypt(payload, padding);
                        if (isValidLength(decrypted.Length))
                        {
                            result = decrypted;
                            return true;
                        }
                    }
                    catch (CryptographicException)
                    {
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        public static string EncryptAesBase64(string text, byte[] key, byte[] iv)
        {
            // Stays CBC: this encrypts EncryptedKey/EncryptedIV and the SqlCipher asset-DB key, both of which the client decrypts with CBC, so another mode stalls it at "Unpacking game resources".
            // Only the in-session response mode is swept.
            var encrypted = HybridCryptor.EncryptTextAES(Encoding.UTF8.GetBytes(text), key, iv);
            return Convert.ToBase64String(encrypted);
        }

        public static IReadOnlyList<GatewayAesCrypto> GetAesCandidates() =>
            AesSessions.Snapshot().Select(session => new GatewayAesCrypto(session.Key, session.Iv)).ToList();

        public static void TouchAes(byte[] key, byte[] iv)
        {
            RememberAes(key, iv);
        }

        private static void RememberAes(byte[] key, byte[] iv)
        {
            AesSessions.Remember(key, iv, DateTime.UtcNow);
            PersistSessions();
        }

        private static string SignBase64(byte[] data)
        {
            var privateKey = GetGatewayRsaPrivateKey();
            if (string.IsNullOrWhiteSpace(privateKey))
                return "";

            try
            {
                using var rsa = RSA.Create();
                if (!TryImportRsaPrivateKey(rsa, privateKey))
                    return "";

                // SHA1 because that is what the client verifies with - the two rsa.VerifyData calls in HybridCryptor.VerifySignatureKeyAndIVWithRSA both take HashAlgorithmName.SHA1.
                return Convert.ToBase64String(rsa.SignData(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1));
            }
            catch
            {
                return "";
            }
        }

        private static string GetGatewayRsaPrivateKey()
        {
            var privateKey = Environment.GetEnvironmentVariable("SCHALE_GATEWAY_RSA_PRIVATE_KEY");
            if (!string.IsNullOrWhiteSpace(privateKey))
                return privateKey;

            var privateKeyPath = Environment.GetEnvironmentVariable("SCHALE_GATEWAY_RSA_PRIVATE_KEY_PATH");
            if (string.IsNullOrWhiteSpace(privateKeyPath))
                privateKeyPath = Config.Instance.ServerConfiguration.GatewayRsaPrivateKeyPath;

            if (!string.IsNullOrWhiteSpace(privateKeyPath))
            {
                privateKeyPath = ResolvePath(privateKeyPath);
                if (File.Exists(privateKeyPath))
                    return File.ReadAllText(privateKeyPath);
            }

            var defaultPrivateKeyPath = Path.Combine(Config.ConfigDirectory, "GatewayPrivateKey.pem");
            if (File.Exists(defaultPrivateKeyPath))
                return File.ReadAllText(defaultPrivateKeyPath);

            return Config.Instance.ServerConfiguration.GatewayRsaPrivateKeyPem;
        }

        private static bool TryImportRsaPrivateKey(RSA rsa, string privateKey)
        {
            privateKey = privateKey.Trim();

            try
            {
                if (privateKey.Contains("BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    rsa.ImportFromPem(privateKey);
                    return true;
                }

                var keyBytes = Convert.FromBase64String(privateKey);

                try
                {
                    rsa.ImportPkcs8PrivateKey(keyBytes, out _);
                    return true;
                }
                catch (CryptographicException)
                {
                }

                rsa.ImportRSAPrivateKey(keyBytes, out _);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolvePath(string path)
        {
            if (Path.IsPathRooted(path))
                return path;

            var basePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            return File.Exists(basePath) ? basePath : Path.GetFullPath(path);
        }

        private static void PersistSessions()
        {
            try
            {
                lock (PersistLock)
                {
                    var dir = Config.ConfigDirectory;
                    if (!Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    File.WriteAllText(PersistPath, AesSessions.Serialize());
                }
            }
            catch
            {
                // Persistence is best-effort; never let it break a live handshake.
            }
        }

        private static void LoadPersistedSessions()
        {
            try
            {
                if (File.Exists(PersistPath))
                    AesSessions.Load(File.ReadAllText(PersistPath));
            }
            catch
            {
                // Corrupt/missing persistence -> start empty.
            }
        }
    }
}
