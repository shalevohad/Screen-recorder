// ==========================================
// File: Features/Extractor/Services/Engine/NoSignalPatternService.cs
// ==========================================
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace ITB_SCREEN_RECORDER.Features.Extractor.Services
{
    public class NoSignalPatternService : INoSignalPatternService
    {
        private readonly ILogger<NoSignalPatternService> _logger;
        private static byte[]? _noSignalFrameCache;
        private static readonly ConcurrentDictionary<string, byte[]> _blackTilesCache = new();
        private static readonly SemaphoreSlim _initLock = new(1, 1);

        public NoSignalPatternService(ILogger<NoSignalPatternService> logger)
        {
            _logger = logger;
        }

        public async Task<byte[]> GetOrCreateNoSignalFrameAsync(string ffmpegPath, CancellationToken ct = default)
        {
            if (_noSignalFrameCache != null && _noSignalFrameCache.Length > 0)
            {
                return _noSignalFrameCache;
            }

            await _initLock.WaitAsync(ct);
            try
            {
                if (_noSignalFrameCache != null && _noSignalFrameCache.Length > 0)
                {
                    return _noSignalFrameCache;
                }

                _noSignalFrameCache = CreateSolidBitmapBytes(1280, 720, 20, 20, 24);
                return _noSignalFrameCache;
            }
            finally
            {
                _initLock.Release();
            }
        }

        public async Task<byte[]> GetOrCreateBlackTileAsync(string ffmpegPath, int width, int height, int frameCount, CancellationToken ct = default)
        {
            string key = $"{width}x{height}_{frameCount}";
            if (_blackTilesCache.TryGetValue(key, out var cachedBytes)) return cachedBytes;

            var tileBytes = CreateSolidBitmapBytes(width, height, 10, 15, 29);
            _blackTilesCache.TryAdd(key, tileBytes);
            return await Task.FromResult(tileBytes);
        }

        private static byte[] CreateSolidBitmapBytes(int width, int height, byte r, byte g, byte b)
        {
            if (width <= 0 || height <= 0)
            {
                return Array.Empty<byte>();
            }

            int stride = width * 3;
            while ((stride % 4) != 0) stride++;
            int pixelDataSize = stride * height;
            int fileSize = 54 + pixelDataSize;
            byte[] bmp = new byte[fileSize];

            bmp[0x00] = 0x42; bmp[0x01] = 0x4D;
            bmp[0x02] = (byte)(fileSize & 0xFF);
            bmp[0x03] = (byte)((fileSize >> 8) & 0xFF);
            bmp[0x04] = (byte)((fileSize >> 16) & 0xFF);
            bmp[0x05] = (byte)((fileSize >> 24) & 0xFF);

            bmp[0x0A] = 0x36;
            bmp[0x0E] = 0x28;
            bmp[0x12] = (byte)(width & 0xFF);
            bmp[0x13] = (byte)((width >> 8) & 0xFF);
            bmp[0x14] = (byte)((width >> 16) & 0xFF);
            bmp[0x15] = (byte)((width >> 24) & 0xFF);
            bmp[0x16] = (byte)(height & 0xFF);
            bmp[0x17] = (byte)((height >> 8) & 0xFF);
            bmp[0x18] = (byte)((height >> 16) & 0xFF);
            bmp[0x19] = (byte)((height >> 24) & 0xFF);
            bmp[0x1A] = 0x01;
            bmp[0x1C] = 0x18;
            bmp[0x22] = (byte)(pixelDataSize & 0xFF);
            bmp[0x23] = (byte)((pixelDataSize >> 8) & 0xFF);
            bmp[0x24] = (byte)((pixelDataSize >> 16) & 0xFF);
            bmp[0x25] = (byte)((pixelDataSize >> 24) & 0xFF);
            bmp[0x26] = 0x0C;
            bmp[0x27] = 0x0B;
            bmp[0x2A] = 0x00;
            bmp[0x2B] = 0x00;
            bmp[0x2E] = 0x00;
            bmp[0x2F] = 0x00;
            bmp[0x32] = 0x00;
            bmp[0x33] = 0x00;
            bmp[0x34] = 0x00;
            bmp[0x35] = 0x00;

            int offset = 54;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bmp[offset++] = b;
                    bmp[offset++] = g;
                    bmp[offset++] = r;
                }

                while ((offset - 54) % stride != 0)
                {
                    bmp[offset++] = 0;
                }
            }

            return bmp;
        }
    }
}
