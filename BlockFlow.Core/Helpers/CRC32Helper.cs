namespace BlockFlow.Core.Helpers
{
    public class CRC32Helper
    {
        private static readonly uint[] Crc32Table;

        static CRC32Helper()
        {
            // Initialize the CRC table
            Crc32Table = new uint[256];
            const uint polynomial = 0xEDB88320;

            for (uint i = 0; i < 256; i++)
            {
                uint crc = i;
                for (int j = 8; j > 0; j--)
                {
                    if ((crc & 1) == 1)
                    {
                        crc = (crc >> 1) ^ polynomial;
                    }
                    else
                    {
                        crc >>= 1;
                    }
                }
                Crc32Table[i] = crc;
            }
        }

        public static uint ComputeChecksum(byte[] data)
        {
            uint crc = 0xFFFFFFFF;

            foreach (byte b in data)
            {
                byte tableIndex = (byte)((crc ^ b) & 0xFF);
                crc = (crc >> 8) ^ Crc32Table[tableIndex];
            }

            return ~crc; // Finalize the CRC by inverting all bits
        }
    }
}
