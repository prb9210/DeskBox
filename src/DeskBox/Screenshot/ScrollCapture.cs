using System;
using System.Threading;
using System.Threading.Tasks;
using DeskBox.Platform;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace DeskBox.Screenshot;

/// <summary>
/// 滚动截图：被动拼接。用户自己滚轮，会话按 250 ms 抓帧，用「上一帧尾部 vs 新帧头部」
/// 的差值找位移，位移为正才追加新行；连续 3 秒没有位移就结束。
/// 不合成滚轮事件，所以不会和目标窗口抢焦点，也不会误滚到别的窗口。
/// </summary>
internal static class ScrollCapture
{
    private const int TickMs = 250;
    private const int IdleMs = 3000;
    private const int MaxSheetRows = 30000;

    public static async Task<SoftwareBitmap?> RunAsync(RectInt32 region, CancellationToken token)
    {
        if (region.Width < 40 || region.Height < 40)
        {
            return null;
        }

        ScrollSheet sheet = new(region.Width, region.Height);
        DateTime lastChange = DateTime.UtcNow;

        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TickMs, token).ConfigureAwait(true);

            byte[]? frame = GrabRegion(region);
            if (frame is null)
            {
                break;
            }

            if (sheet.Rows == 0)
            {
                sheet.Seed(frame);
                lastChange = DateTime.UtcNow;
                continue;
            }

            if (sheet.TryAppend(frame, out int appended))
            {
                if (appended > 0)
                {
                    lastChange = DateTime.UtcNow;
                }
            }

            if (sheet.Rows >= MaxSheetRows)
            {
                break;
            }

            if ((DateTime.UtcNow - lastChange).TotalMilliseconds > IdleMs)
            {
                break;
            }
        }

        return sheet.Build();
    }

    private static byte[]? GrabRegion(RectInt32 region)
    {
        SoftwareBitmap? full = ScreenCapture.CaptureVirtualScreen(out CaptureBounds bounds);
        if (full is null)
        {
            return null;
        }

        int left = Math.Clamp(region.X - bounds.X, 0, bounds.Width);
        int top = Math.Clamp(region.Y - bounds.Y, 0, bounds.Height);
        int width = Math.Clamp(region.Width, 1, bounds.Width - left);
        int height = Math.Clamp(region.Height, 1, bounds.Height - top);
        if (width < 8 || height < 8)
        {
            return null;
        }

        int stride = full.PixelWidth * 4;
        byte[] source = new byte[stride * full.PixelHeight];
        var buffer = new Windows.Storage.Streams.Buffer((uint)source.Length);
        full.CopyToBuffer(buffer);
        using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer))
        {
            reader.ReadBytes(source);
        }

        byte[] crop = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
        {
            System.Buffer.BlockCopy(source, ((top + row) * stride) + (left * 4), crop, row * width * 4, width * 4);
        }

        return crop;
    }

    /// <summary>Growing vertical canvas with overlap detection.</summary>
    private sealed class ScrollSheet
    {
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _sheet;
        private byte[] _last = Array.Empty<byte>();

        public ScrollSheet(int width, int height)
        {
            _width = width;
            _height = height;
            _sheet = new byte[width * Math.Min(MaxSheetRows, height * 6) * 4];
        }

        public int Rows { get; private set; }

        public void Seed(byte[] frame)
        {
            _last = frame;
            System.Buffer.BlockCopy(frame, 0, _sheet, 0, frame.Length);
            Rows = _height;
        }

        /// <summary>
        /// Finds the vertical shift between the last frame and this one; appends the
        /// rows that scrolled in. Returns false when the frame is unusable.
        /// </summary>
        public bool TryAppend(byte[] frame, out int appended)
        {
            appended = 0;
            int shift = FindShift(frame);
            _last = frame;
            if (shift <= 0)
            {
                return true;
            }

            int room = (_sheet.Length / 4 / _width) - Rows;
            int take = Math.Min(shift, room);
            if (take <= 0)
            {
                return true;
            }

            // New content is the bottom `shift` rows of the fresh frame.
            int startRow = _height - shift;
            System.Buffer.BlockCopy(
                frame,
                startRow * _width * 4,
                _sheet,
                Rows * _width * 4,
                take * _width * 4);
            Rows += take;
            appended = take;
            return true;
        }

        public SoftwareBitmap? Build()
        {
            if (Rows <= 0)
            {
                return null;
            }

            var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, _width, Rows, BitmapAlphaMode.Premultiplied);
            byte[] output = new byte[_width * Rows * 4];
            System.Buffer.BlockCopy(_sheet, 0, output, 0, output.Length);
            bitmap.CopyFromBuffer(Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(output));
            return bitmap;
        }

        /// <summary>Samples a sparse grid so the search stays O(shift × 400 px).</summary>
        private int FindShift(byte[] frame)
        {
            int maxShift = _height / 2;
            if (maxShift < 8 || _last.Length != frame.Length)
            {
                return 0;
            }

            int stride = _width * 4;
            int stepX = Math.Max(4, _width / 24);
            int stepY = Math.Max(4, _height / 40);

            int bestShift = 0;
            double bestScore = double.MaxValue;

            for (int shift = 4; shift <= maxShift; shift += 2)
            {
                long sum = 0;
                int count = 0;
                for (int y = 0; y + shift < _height; y += stepY)
                {
                    int oldRow = (y + shift) * stride;
                    int newRow = y * stride;
                    for (int x = 0; x < _width; x += stepX)
                    {
                        int o = oldRow + (x * 4);
                        int n = newRow + (x * 4);
                        sum += Math.Abs(_last[o] - frame[n])
                             + Math.Abs(_last[o + 1] - frame[n + 1])
                             + Math.Abs(_last[o + 2] - frame[n + 2]);
                        count += 3;
                    }
                }

                if (count == 0)
                {
                    continue;
                }

                double score = (double)sum / count;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestShift = shift;
                }
            }

            // Sub-pixel scrolling and anti-aliasing blur the match; 6/255 is a good cut.
            return bestScore <= 6.0 ? bestShift : 0;
        }
    }
}
