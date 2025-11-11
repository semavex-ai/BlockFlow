using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BlockFlow.Core.Models
{
    /// <summary>
    /// The DB model for a Block
    /// </summary>
    public class Block<T>
        where T : BlockBase, new()
    {
        public long Id { get; set; }
        public int ChainIndex { get; set; }
        public DateTime CreatedDate { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedDate { get; set; }
        public byte[] Data { get; set; } = [];
        public byte[]? PrevHash { get; set; }
        public required byte[] Hash { get; set; }

        public static async Task<string> BuildBlockName(Type blockType)
        {
            byte[] data = Encoding.UTF8.GetBytes(blockType.Name);
            await using var stream = new MemoryStream(data);

            // Compute SHA-256 hash (case-sensitive)
            byte[] hashBytes = await SHA256.HashDataAsync(stream);

            // Convert to Base36 (0-9 + A-Z)
            const string chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            BigInteger number = new(hashBytes, isUnsigned: true, isBigEndian: true);

            StringBuilder sb = new();
            while (number > 0)
            {
                sb.Insert(0, chars[(int)(number % 36)]);
                number /= 36;
            }

            // Take at most 20 characters
            string id = sb.ToString();
            if (id.Length > 20) id = id[..20];

            return id.ToLower();
        }
    }   
    
    public class BlockHistory<T>: Block<T> where T : BlockBase, new()
    {
        public long BlockId { get; set; }
    }
}
