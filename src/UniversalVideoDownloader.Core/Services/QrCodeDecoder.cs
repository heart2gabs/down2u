using System.Text;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Lightweight, 100% offline, zero-dependency QR Code decoder for screen captures (Versions 1–6,
/// standard upright/slightly skewed QR codes, Byte/Alphanumeric/Numeric modes). Designed for
/// fast execution (&lt;15ms) on cropped screenshot regions without external barcode NuGet packages.
/// </summary>
public static class QrCodeDecoder
{
    // 32 valid 15-bit BCH(15,5) format info strings indexed by (ecBits << 3 | mask),
    // XORed with QR format mask 0x5412.
    private static readonly int[] ValidFormatInfos =
    [
        0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0,
        0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976,
        0x1689, 0x13BE, 0x1CE7, 0x19D0, 0x0762, 0x0255, 0x0D0C, 0x083B,
        0x355F, 0x3068, 0x3F31, 0x3A06, 0x24B4, 0x2183, 0x2EDA, 0x2BED
    ];

    private static readonly int[] AlignmentCenterByVersion = [0, 0, 18, 22, 26, 30, 34];

    private const string AlphanumericTable = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    public static string? TryDecode(CaptureImageBuffer buffer)
    {
        if (buffer is null || buffer.Width < 21 || buffer.Height < 21 || buffer.BgraPixels.Length < buffer.Stride * buffer.Height)
            return null;

        try
        {
            // Downsample huge captures to keep scanning snappy (<15ms)
            var scale = 1;
            while (Math.Max(buffer.Width / scale, buffer.Height / scale) > 1200)
                scale++;

            var w = buffer.Width / scale;
            var h = buffer.Height / scale;
            var gray = new byte[w * h];
            long lumSum = 0;

            for (var y = 0; y < h; y++)
            {
                var srcRow = (y * scale) * buffer.Stride;
                var dstRow = y * w;
                for (var x = 0; x < w; x++)
                {
                    var off = srcRow + (x * scale) * 4;
                    var lum = (byte)((buffer.BgraPixels[off + 2] * 30 + buffer.BgraPixels[off + 1] * 59 + buffer.BgraPixels[off] * 11) / 100);
                    gray[dstRow + x] = lum;
                    lumSum += lum;
                }
            }

            // Compute Otsu threshold for clean binarization on light or dark themes
            var threshold = ComputeOtsuThreshold(gray);
            var dark = new bool[w * h];
            for (var i = 0; i < gray.Length; i++)
                dark[i] = gray[i] < threshold;

            var candidates = FindFinderPatterns(dark, w, h);
            if (candidates.Count < 3)
                return null;

            // Try top candidate triples (ordered by cluster confidence)
            var top = candidates.OrderByDescending(c => c.Count).Take(8).ToList();
            for (var a = 0; a < top.Count; a++)
            {
                for (var b = a + 1; b < top.Count; b++)
                {
                    for (var c = b + 1; c < top.Count; c++)
                    {
                        var decoded = TryDecodeTriple(dark, w, h, top[a], top[b], top[c]);
                        if (!string.IsNullOrWhiteSpace(decoded))
                            return decoded;
                    }
                }
            }
        }
        catch
        {
            // Best-effort QR detection; never break OCR
        }

        return null;
    }

    private sealed class FinderCandidate
    {
        public double X;
        public double Y;
        public double ModuleSize;
        public int Count;
    }

    private static int ComputeOtsuThreshold(byte[] gray)
    {
        var hist = new int[256];
        foreach (var g in gray) hist[g]++;

        var total = gray.Length;
        double sum = 0;
        for (var t = 0; t < 256; t++) sum += t * hist[t];

        double sumB = 0;
        int wB = 0;
        double maxVar = -1;
        int best = 128;

        for (var t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            var wF = total - wB;
            if (wF == 0) break;

            sumB += t * hist[t];
            var mB = sumB / wB;
            var mF = (sum - sumB) / wF;
            var diff = mB - mF;
            var between = (double)wB * wF * diff * diff;
            if (between > maxVar)
            {
                maxVar = between;
                best = t;
            }
        }

        return best;
    }

    private static List<FinderCandidate> FindFinderPatterns(bool[] dark, int w, int h)
    {
        var candidates = new List<FinderCandidate>();
        var rowStep = Math.Max(1, h / 260);
        var stateCount = new int[5];

        for (var y = 0; y < h; y += rowStep)
        {
            Array.Clear(stateCount, 0, 5);
            var currentState = 0;
            var rowOff = y * w;

            for (var x = 0; x < w; x++)
            {
                if (dark[rowOff + x])
                {
                    if ((currentState & 1) == 1)
                        currentState++;
                    stateCount[currentState]++;
                }
                else
                {
                    if ((currentState & 1) == 0)
                    {
                        if (currentState == 4)
                        {
                            if (IsFinderRatio(stateCount))
                            {
                                var total = stateCount[0] + stateCount[1] + stateCount[2] + stateCount[3] + stateCount[4];
                                var modSize = total / 7.0;
                                var centerX = x - stateCount[4] - stateCount[3] - stateCount[2] / 2.0;
                                if (VerifyVertical(dark, w, h, (int)Math.Round(centerX), y, modSize, out var centerY))
                                {
                                    MergeCandidate(candidates, centerX, centerY, modSize);
                                }
                            }
                            stateCount[0] = stateCount[2];
                            stateCount[1] = stateCount[3];
                            stateCount[2] = stateCount[4];
                            stateCount[3] = 1;
                            stateCount[4] = 0;
                            currentState = 3;
                        }
                        else
                        {
                            currentState++;
                            stateCount[currentState]++;
                        }
                    }
                    else
                    {
                        stateCount[currentState]++;
                    }
                }
            }
        }

        return candidates;
    }

    private static bool IsFinderRatio(int[] s)
    {
        var total = s[0] + s[1] + s[2] + s[3] + s[4];
        if (total < 7) return false;
        var mod = total / 7.0;
        var tol = mod * 0.55;
        return Math.Abs(mod - s[0]) < tol &&
               Math.Abs(mod - s[1]) < tol &&
               Math.Abs(3 * mod - s[2]) < 3 * tol &&
               Math.Abs(mod - s[3]) < tol &&
               Math.Abs(mod - s[4]) < tol;
    }

    private static bool VerifyVertical(bool[] dark, int w, int h, int cx, int startY, double expectedMod, out double centerY)
    {
        centerY = startY;
        if (cx < 0 || cx >= w || startY < 0 || startY >= h || !dark[startY * w + cx])
            return false;

        var maxRun = (int)Math.Ceiling(expectedMod * 5);
        var s = new int[5];

        var y = startY;
        while (y >= 0 && dark[y * w + cx] && s[2] <= maxRun) { s[2]++; y--; }
        if (y < 0 || s[2] > maxRun) return false;
        while (y >= 0 && !dark[y * w + cx] && s[1] <= maxRun) { s[1]++; y--; }
        if (y < 0 || s[1] > maxRun) return false;
        while (y >= 0 && dark[y * w + cx] && s[0] <= maxRun) { s[0]++; y--; }
        if (s[0] == 0 || s[0] > maxRun) return false;

        y = startY + 1;
        while (y < h && dark[y * w + cx] && s[2] <= maxRun) { s[2]++; y++; }
        if (y >= h || s[2] > maxRun) return false;
        while (y < h && !dark[y * w + cx] && s[3] <= maxRun) { s[3]++; y++; }
        if (y >= h || s[3] > maxRun) return false;
        while (y < h && dark[y * w + cx] && s[4] <= maxRun) { s[4]++; y++; }
        if (s[4] == 0 || s[4] > maxRun) return false;

        if (!IsFinderRatio(s)) return false;

        centerY = y - s[4] - s[3] - s[2] / 2.0;
        return true;
    }

    private static void MergeCandidate(List<FinderCandidate> list, double x, double y, double modSize)
    {
        foreach (var c in list)
        {
            if (Math.Abs(c.X - x) <= modSize * 2.5 &&
                Math.Abs(c.Y - y) <= modSize * 2.5 &&
                Math.Abs(c.ModuleSize - modSize) <= Math.Max(1.5, modSize * 0.45))
            {
                var n = c.Count + 1;
                c.X = (c.X * c.Count + x) / n;
                c.Y = (c.Y * c.Count + y) / n;
                c.ModuleSize = (c.ModuleSize * c.Count + modSize) / n;
                c.Count = n;
                return;
            }
        }

        list.Add(new FinderCandidate { X = x, Y = y, ModuleSize = modSize, Count = 1 });
    }

    private static string? TryDecodeTriple(
        bool[] dark,
        int w,
        int h,
        FinderCandidate p0,
        FinderCandidate p1,
        FinderCandidate p2)
    {
        // Identify the corner forming the ~90-degree angle (Top-Left)
        var d01 = DistSq(p0, p1);
        var d12 = DistSq(p1, p2);
        var d02 = DistSq(p0, p2);

        FinderCandidate tl, a, b;
        if (d12 >= d01 && d12 >= d02) { tl = p0; a = p1; b = p2; }
        else if (d02 >= d01 && d02 >= d12) { tl = p1; a = p0; b = p2; }
        else { tl = p2; a = p0; b = p1; }

        // Check right angle and roughly equal leg lengths
        var vAx = a.X - tl.X;
        var vAy = a.Y - tl.Y;
        var vBx = b.X - tl.X;
        var vBy = b.Y - tl.Y;
        var lenA = Math.Sqrt(vAx * vAx + vAy * vAy);
        var lenB = Math.Sqrt(vBx * vBx + vBy * vBy);
        if (lenA < 20 || lenB < 20) return null;
        if (Math.Abs(lenA - lenB) / Math.Max(lenA, lenB) > 0.18) return null;

        var cosAngle = (vAx * vBx + vAy * vBy) / (lenA * lenB);
        if (Math.Abs(cosAngle) > 0.2) return null;

        // Cross product determines which is Top-Right vs Bottom-Left in screen coordinates (+Y down):
        // (TR - TL) x (BL - TL) > 0
        var cross = vAx * vBy - vAy * vBx;
        var tr = cross > 0 ? a : b;
        var bl = cross > 0 ? b : a;

        var avgMod = (tl.ModuleSize + tr.ModuleSize + bl.ModuleSize) / 3.0;
        if (avgMod < 1.0) return null;

        var avgDist = (lenA + lenB) / 2.0;
        var estDim = (int)Math.Round(avgDist / avgMod) + 7;
        // Snap to valid QR dimension (version 1..6 => dim 21, 25, 29, 33, 37, 41)
        var version = Math.Clamp((int)Math.Round((estDim - 17) / 4.0), 1, 6);
        var dim = 17 + 4 * version;

        // Sample the dim x dim grid using affine mapping from TL(3.5,3.5), TR(dim-3.5,3.5), BL(3.5,dim-3.5)
        var spanMod = dim - 7.0;
        var ux = (tr.X - tl.X) / spanMod;
        var uy = (tr.Y - tl.Y) / spanMod;
        var vx = (bl.X - tl.X) / spanMod;
        var vy = (bl.Y - tl.Y) / spanMod;

        var grid = new bool[dim, dim];
        for (var r = 0; r < dim; r++)
        {
            for (var c = 0; c < dim; c++)
            {
                var sx = tl.X + (c - 3.0) * ux + (r - 3.0) * vx;
                var sy = tl.Y + (c - 3.0) * uy + (r - 3.0) * vy;
                var ix = (int)Math.Round(sx);
                var iy = (int)Math.Round(sy);
                if (ix >= 0 && ix < w && iy >= 0 && iy < h)
                    grid[r, c] = dark[iy * w + ix];
            }
        }

        // Verify the 3 finder pattern centers are dark
        if (!grid[3, 3] || !grid[3, dim - 4] || !grid[dim - 4, 3])
            return null;

        // Read format info bits (primary around TL)
        var fmt1 = ReadFormatInfoPrimary(grid);
        var fmt2 = ReadFormatInfoSecondary(grid, dim);
        var bestIdx = MatchFormatInfo(fmt1, fmt2);
        if (bestIdx < 0)
            return null;

        var maskPattern = bestIdx & 7;
        var bytes = ExtractDataBytes(grid, dim, version, maskPattern);
        return DecodeBitStream(bytes, version);
    }

    private static int ReadFormatInfoPrimary(bool[,] g)
    {
        var bits = 0;
        int[] cols = [0, 1, 2, 3, 4, 5, 7, 8];
        foreach (var c in cols)
            bits = (bits << 1) | (g[8, c] ? 1 : 0);
        int[] rows = [7, 5, 4, 3, 2, 1, 0];
        foreach (var r in rows)
            bits = (bits << 1) | (g[r, 8] ? 1 : 0);
        return bits;
    }

    private static int ReadFormatInfoSecondary(bool[,] g, int dim)
    {
        var bits = 0;
        for (var r = dim - 1; r >= dim - 7; r--)
            bits = (bits << 1) | (g[r, 8] ? 1 : 0);
        for (var c = dim - 8; c < dim; c++)
            bits = (bits << 1) | (g[8, c] ? 1 : 0);
        return bits;
    }

    private static int MatchFormatInfo(int fmt1, int fmt2)
    {
        var bestIdx = -1;
        var bestDist = int.MaxValue;
        for (var i = 0; i < ValidFormatInfos.Length; i++)
        {
            var d1 = PopCount(fmt1 ^ ValidFormatInfos[i]);
            var d2 = PopCount(fmt2 ^ ValidFormatInfos[i]);
            var d = Math.Min(d1, d2);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        return bestDist <= 3 ? bestIdx : -1;
    }

    private static byte[] ExtractDataBytes(bool[,] g, int dim, int version, int mask)
    {
        var isFunction = BuildFunctionMask(dim, version);
        var bytes = new List<byte>(128);
        var curByte = 0;
        var bitCount = 0;
        var upward = true;

        for (var col = dim - 1; col > 0; col -= 2)
        {
            if (col == 6) col--; // Skip vertical timing column

            for (var i = 0; i < dim; i++)
            {
                var row = upward ? (dim - 1 - i) : i;
                for (var dx = 0; dx < 2; dx++)
                {
                    var c = col - dx;
                    if (isFunction[row, c])
                        continue;

                    var bit = g[row, c] ^ IsMasked(mask, row, c);
                    curByte = (curByte << 1) | (bit ? 1 : 0);
                    bitCount++;
                    if (bitCount == 8)
                    {
                        bytes.Add((byte)curByte);
                        curByte = 0;
                        bitCount = 0;
                    }
                }
            }
            upward = !upward;
        }

        return [.. bytes];
    }

    private static bool[,] BuildFunctionMask(int dim, int version)
    {
        var f = new bool[dim, dim];

        // 3 Finder + separators + format info zones
        MarkRect(f, 0, 0, 9, 9);
        MarkRect(f, 0, dim - 8, 9, 8);
        MarkRect(f, dim - 8, 0, 8, 9);

        // Timing patterns
        for (var i = 0; i < dim; i++)
        {
            f[6, i] = true;
            f[i, 6] = true;
        }

        // Alignment pattern for versions 2..6
        if (version >= 2 && version < AlignmentCenterByVersion.Length)
        {
            var center = AlignmentCenterByVersion[version];
            MarkRect(f, center - 2, center - 2, 5, 5);
        }

        return f;
    }

    private static void MarkRect(bool[,] f, int r0, int c0, int h, int w)
    {
        var dim = f.GetLength(0);
        for (var r = Math.Max(0, r0); r < Math.Min(dim, r0 + h); r++)
            for (var c = Math.Max(0, c0); c < Math.Min(dim, c0 + w); c++)
                f[r, c] = true;
    }

    private static bool IsMasked(int mask, int r, int c) => mask switch
    {
        0 => (r + c) % 2 == 0,
        1 => r % 2 == 0,
        2 => c % 3 == 0,
        3 => (r + c) % 3 == 0,
        4 => ((r / 2) + (c / 3)) % 2 == 0,
        5 => ((r * c) % 2 + (r * c) % 3) == 0,
        6 => (((r * c) % 2 + (r * c) % 3) % 2) == 0,
        7 => (((r + c) % 2 + (r * c) % 3) % 2) == 0,
        _ => false
    };

    private static string? DecodeBitStream(byte[] bytes, int version)
    {
        if (bytes.Length < 4)
            return null;

        var bitPos = 0;
        var totalBits = bytes.Length * 8;
        var sb = new StringBuilder();

        int ReadBits(int count)
        {
            if (bitPos + count > totalBits) return -1;
            var val = 0;
            for (var i = 0; i < count; i++)
            {
                var bIdx = bitPos >> 3;
                var bOff = 7 - (bitPos & 7);
                val = (val << 1) | ((bytes[bIdx] >> bOff) & 1);
                bitPos++;
            }
            return val;
        }

        while (bitPos + 4 <= totalBits)
        {
            var mode = ReadBits(4);
            if (mode <= 0)
                break;

            if (mode == 0b0100) // Byte mode (UTF-8 / ISO-8859-1)
            {
                var count = ReadBits(version <= 9 ? 8 : 16);
                if (count <= 0 || count > 180 || bitPos + count * 8 > totalBits)
                    break;
                var payload = new byte[count];
                for (var i = 0; i < count; i++)
                {
                    var b = ReadBits(8);
                    if (b < 0) return null;
                    payload[i] = (byte)b;
                }
                sb.Append(Encoding.UTF8.GetString(payload));
            }
            else if (mode == 0b0010) // Alphanumeric mode
            {
                var count = ReadBits(version <= 9 ? 9 : 11);
                if (count <= 0 || count > 220) break;
                var remaining = count;
                while (remaining >= 2)
                {
                    var v = ReadBits(11);
                    if (v < 0 || v >= 45 * 45) return null;
                    sb.Append(AlphanumericTable[v / 45]);
                    sb.Append(AlphanumericTable[v % 45]);
                    remaining -= 2;
                }
                if (remaining == 1)
                {
                    var v = ReadBits(6);
                    if (v < 0 || v >= 45) return null;
                    sb.Append(AlphanumericTable[v]);
                }
            }
            else if (mode == 0b0001) // Numeric mode
            {
                var count = ReadBits(version <= 9 ? 10 : 12);
                if (count <= 0 || count > 300) break;
                var remaining = count;
                while (remaining >= 3)
                {
                    var v = ReadBits(10);
                    if (v < 0 || v > 999) return null;
                    sb.Append(v.ToString("D3"));
                    remaining -= 3;
                }
                if (remaining == 2)
                {
                    var v = ReadBits(7);
                    if (v < 0 || v > 99) return null;
                    sb.Append(v.ToString("D2"));
                }
                else if (remaining == 1)
                {
                    var v = ReadBits(4);
                    if (v < 0 || v > 9) return null;
                    sb.Append(v);
                }
            }
            else
            {
                break;
            }
        }

        var result = sb.ToString().Trim();
        if (result.Length < 2)
            return null;

        // Sanity filter: reject garbled binary noise
        var printable = result.Count(ch => !char.IsControl(ch) || ch is '\r' or '\n' or '\t');
        return printable >= result.Length * 0.9 ? result : null;
    }

    private static double DistSq(FinderCandidate a, FinderCandidate b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private static int PopCount(int v)
    {
        var c = 0;
        while (v != 0) { v &= v - 1; c++; }
        return c;
    }
}
