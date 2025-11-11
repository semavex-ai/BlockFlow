using Newtonsoft.Json;
using System.Text;

namespace BlockFlow.Core.Helpers
{
    public static class ByteaHelper
    {
        /// <summary>
        /// Convert an object to a byte array
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="obj"></param>
        /// <returns></returns>
        public static byte[] ObjectToByteArray(object obj)
        {
            ArgumentNullException.ThrowIfNull(obj);

            string jsonString = JsonConvert.SerializeObject(obj);
            return Encoding.UTF8.GetBytes(jsonString);
        }

        /// <summary>
        /// Convert a byte array to an Object
        /// </summary>
        /// <param name="arrBytes"></param>
        /// <returns></returns>
        public static T? ByteArrayToObject<T>(byte[] arrBytes)
        {
            if (arrBytes == null || arrBytes.Length == 0)
                return default;

            string jsonString = Encoding.UTF8.GetString(arrBytes);
            return JsonConvert.DeserializeObject<T>(jsonString);
        }
    }
}
