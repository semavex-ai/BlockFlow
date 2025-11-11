using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;

namespace BlockFlow.Core.Helpers
{
    public class CryptHelper(string encryptionKey, string encryptionIV)
    {
        private readonly string _encryptionKey = encryptionKey;
        private readonly string _encryptionIV = encryptionIV;
        
        private static async Task<string> SHA256_Hash(object value)
        {
            // Compute SHA-256
            byte[] hashBytes = await ComputeSHA256(value);

            return Convert.ToBase64String(hashBytes);
        }

        public static async Task<byte[]> ComputeSHA256(object value)
        {
            ArgumentNullException.ThrowIfNull(value);

            // Serialize to JSON for consistent representation
            string json = JsonConvert.SerializeObject(value);

            byte[] data = Encoding.UTF8.GetBytes(json);
            await using var stream = new MemoryStream(data);

            // Compute SHA-256
            byte[] hashBytes = await SHA256.HashDataAsync(stream);

            return hashBytes;
        }

        public static async Task<byte[]> ComputeSHA256(object value, byte[]? prevHash = null)
        {
            ArgumentNullException.ThrowIfNull(value);

            // Convert object to JSON → UTF8 bytes
            byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));

            // Combine with previous hash if exists
            byte[] input = prevHash is null
                ? jsonBytes
                : [.. jsonBytes, .. prevHash];

            await using var stream = new MemoryStream(input);

            // Compute SHA-256
            return await SHA256.HashDataAsync(stream);
        }

        public async Task<byte[]> AES_Encrypt(byte[]? data)
        {
            // Check arguments.
            if (data == null || data.Length <= 0)
                throw new ArgumentNullException("Data");
            if (string.IsNullOrWhiteSpace(_encryptionKey))
                throw new ArgumentNullException("Key");
            if (string.IsNullOrWhiteSpace(_encryptionIV))
                throw new ArgumentNullException("IV");

            string toEnc = Convert.ToBase64String(data);

            // Create an Aes object
            // with the specified key and IV.
            using (Aes aesAlg = Aes.Create())
            {
                string hashedKey = await SHA256_Hash(_encryptionKey);
                string hashedIV = await SHA256_Hash(_encryptionIV);

                aesAlg.Key = Convert.FromBase64String(hashedKey);
                aesAlg.IV = [.. Convert.FromBase64String(hashedIV).Take(16)];

                // Create an encryptor to perform the stream transform.
                ICryptoTransform encryptor = aesAlg.CreateEncryptor(aesAlg.Key, aesAlg.IV);

                // Create the streams used for encryption.
                using (MemoryStream msEncrypt = new())
                {
                    using (CryptoStream csEncrypt = new(msEncrypt, encryptor, CryptoStreamMode.Write))
                    {
                        using (StreamWriter swEncrypt = new(csEncrypt))
                        {
                            //Write all data to the stream.
                            await swEncrypt.WriteAsync(toEnc);
                        }

                        return msEncrypt.ToArray();
                    }
                }
            }
        }

        public async Task<byte[]> AES_Decrypt(byte[]? cipherData)
        {
            // Check arguments.
            if (cipherData == null || cipherData.Length <= 0)
                throw new ArgumentNullException("Data");
            if (string.IsNullOrWhiteSpace(_encryptionKey))
                throw new ArgumentNullException("Key");
            if (string.IsNullOrWhiteSpace(_encryptionIV))
                throw new ArgumentNullException("IV");

            string decrypted = string.Empty;

            // Create an Aes object
            // with the specified key and IV.
            using (Aes aesAlg = Aes.Create())
            {
                string hashedKey = await SHA256_Hash(_encryptionKey);
                string hashedIV = await SHA256_Hash(_encryptionIV);

                aesAlg.Key = Convert.FromBase64String(hashedKey);
                aesAlg.IV = [.. Convert.FromBase64String(hashedIV).Take(16)];

                // Create a decryptor to perform the stream transform.
                ICryptoTransform decryptor = aesAlg.CreateDecryptor(aesAlg.Key, aesAlg.IV);

                // Create the streams used for decryption.
                using (MemoryStream msDecrypt = new(cipherData))
                {
                    using (CryptoStream csDecrypt = new(msDecrypt, decryptor, CryptoStreamMode.Read))
                    {
                        using (StreamReader srDecrypt = new(csDecrypt))
                        {

                            // Read the decrypted bytes from the decrypting stream
                            // and place them in a string.
                            decrypted = await srDecrypt.ReadToEndAsync();
                        }
                    }
                }
            }

            return Convert.FromBase64String(decrypted);
        }
    }
}
