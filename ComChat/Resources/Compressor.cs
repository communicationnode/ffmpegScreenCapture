using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;

namespace ComChat.Resources {
    internal sealed class Compressor {
        // Constructor
        public Compressor() { }

        // Methods
        [SkipLocalsInit]
        public static async Task<Memory<byte>> Compress(Memory<byte> input, CompressionLevel level = CompressionLevel.Optimal) {
            using (var outputStream = new MemoryStream()) {
                using (var brotliStream = new BrotliStream(outputStream, level)) {
                    await brotliStream.WriteAsync(input);
                }

                return outputStream.ToArray().AsMemory();
            }
        }

        [SkipLocalsInit]
        public static async Task<Memory<byte>> Decompress(Memory<byte> compressedData) {
            using (var inputStream = new MemoryStream(compressedData.ToArray()))
            using (var brotliStream = new BrotliStream(inputStream, CompressionMode.Decompress))
            using (var outputStream = new MemoryStream()) {
                await brotliStream.CopyToAsync(outputStream);
                return outputStream.ToArray().AsMemory();
            }
        }
    }
}
