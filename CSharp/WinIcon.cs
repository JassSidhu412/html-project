// WinIcon.cs - Windows .ico reader/writer with layer management for .NET Framework 4.x
// No dependencies besides System.Drawing (+ WPF assemblies unless compiled with /define:NOWPF).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ImageLib
{
    /// <summary>One image inside an .ico file.</summary>
    public sealed class WinIconLayer
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>Colour depth of the stored image (1,4,8,24,32).</summary>
        public int BitsPerPixel { get; private set; }
        /// <summary>True when stored as an embedded PNG (Vista style).</summary>
        public bool IsPng { get; private set; }
        internal byte[] Raw;      // stored data when loaded from a file (re-used untouched on Save)
        int[] _px;                // decoded straight ARGB pixels (cached)

        internal WinIconLayer(int w, int h, int bpp, bool png, byte[] raw) { Width = w; Height = h; BitsPerPixel = bpp; IsPng = png; Raw = raw; }
        internal WinIconLayer(int[] px, int w, int h) { Width = w; Height = h; BitsPerPixel = 32; _px = px; }

        /// <summary>Decoded straight-alpha ARGB pixels (shared cache, do not modify).</summary>
        public int[] GetPixels()
        {
            if (_px == null) _px = WinIcon.DecodeLayer(this);
            return _px;
        }

        /// <summary>New 32bpp ARGB bitmap; caller disposes.</summary>
        public Bitmap ToBitmap()
        {
            int[] px = GetPixels();
            Bitmap b = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
            BitmapData bd = b.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { for (int y = 0; y < Height; y++) Marshal.Copy(px, y * Width, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), Width); }
            finally { b.UnlockBits(bd); }
            return b;
        }

#if !NOWPF
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource()
        {
            System.Windows.Media.Imaging.BitmapSource s = System.Windows.Media.Imaging.BitmapSource.Create(Width, Height, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, GetPixels(), Width * 4);
            s.Freeze(); return s;
        }
#endif
        public override string ToString() { return Width + "x" + Height + " " + BitsPerPixel + "bpp" + (IsPng ? " PNG" : ""); }
    }

    public sealed class WinIcon : IDisposable
    {
        readonly List<WinIconLayer> _layers = new List<WinIconLayer>();
        public static readonly int[] DefaultSizes = { 16, 24, 32, 48, 64, 128, 256 };
        /// <summary>Layers of this size or larger are stored as PNG when saving new layers (default 256).</summary>
        public int PngFromSize = 256;

        public IList<WinIconLayer> Layers { get { return _layers; } }
        public int Count { get { return _layers.Count; } }
        public void Dispose() { _layers.Clear(); }

        // ------------------------------------------------------------ loading
        public static WinIcon Load(string path) { return FromBytes(File.ReadAllBytes(path)); }   // file is not kept locked

        public static WinIcon FromStream(Stream s)
        {
            MemoryStream ms = new MemoryStream(); byte[] buf = new byte[65536]; int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
            return FromBytes(ms.ToArray());
        }

        public static WinIcon FromBytes(byte[] d)
        {
            if (d.Length < 6 || BitConverter.ToUInt16(d, 0) != 0 || (BitConverter.ToUInt16(d, 2) != 1 && BitConverter.ToUInt16(d, 2) != 2)) throw new InvalidDataException("Not an ICO file.");
            int count = BitConverter.ToUInt16(d, 4);
            WinIcon ic = new WinIcon();
            for (int i = 0; i < count; i++)
            {
                int e = 6 + i * 16; if (e + 16 > d.Length) break;
                int w = d[e], h = d[e + 1], bpp = BitConverter.ToUInt16(d, e + 6);
                int size = BitConverter.ToInt32(d, e + 8), off = BitConverter.ToInt32(d, e + 12);
                if (off < 0 || size <= 0 || off + size > d.Length) continue;
                byte[] raw = new byte[size]; Buffer.BlockCopy(d, off, raw, 0, size);
                bool png = size > 8 && raw[0] == 0x89 && raw[1] == 'P' && raw[2] == 'N' && raw[3] == 'G';
                if (png)
                {
                    w = (int)(((uint)raw[16] << 24) | ((uint)raw[17] << 16) | ((uint)raw[18] << 8) | raw[19]);
                    h = (int)(((uint)raw[20] << 24) | ((uint)raw[21] << 16) | ((uint)raw[22] << 8) | raw[23]);
                    int depth = raw[24], ctype = raw[25];
                    int ch = ctype == 6 ? 4 : ctype == 2 ? 3 : ctype == 4 ? 2 : 1;
                    if (bpp == 0) bpp = depth * ch;
                }
                else if (size >= 40)
                {
                    int dw = BitConverter.ToInt32(raw, 4), dh = BitConverter.ToInt32(raw, 8) / 2;
                    if (dw > 0) w = dw; if (dh > 0) h = dh;
                    int b = BitConverter.ToUInt16(raw, 14); if (b > 0) bpp = b;
                }
                if (w == 0) w = 256; if (h == 0) h = 256;
                ic._layers.Add(new WinIconLayer(w, h, bpp, png, raw));
            }
            return ic;
        }

        /// <summary>Creates an icon from a System.Drawing.Icon (all stored sizes when it came from a file/stream).</summary>
        public static WinIcon FromIcon(Icon icon)
        {
            using (MemoryStream ms = new MemoryStream()) { icon.Save(ms); return FromBytes(ms.ToArray()); }
        }

        /// <summary>Builds an icon from one bitmap, resampled to each size (default 16..256).</summary>
        public static WinIcon FromBitmap(Bitmap bmp, params int[] sizes)
        {
            WinIcon ic = new WinIcon();
            if (sizes == null || sizes.Length == 0) sizes = DefaultSizes;
            foreach (int s in sizes) ic.Add(bmp, s);
            return ic;
        }

        // ------------------------------------------------------------ layer management
        /// <summary>Adds the bitmap at its own size (max 256).</summary>
        public WinIconLayer Add(Bitmap bmp) { return Add(bmp, Math.Max(bmp.Width, bmp.Height)); }

        /// <summary>Adds the bitmap resampled (aspect preserved, centred) into a size x size layer. Replaces an existing layer of that size.</summary>
        public WinIconLayer Add(Bitmap bmp, int size)
        {
            if (size < 1 || size > 256) throw new ArgumentOutOfRangeException("size", "Icon layers must be 1..256 pixels.");
            Remove(size);
            int[] px;
            if (bmp.Width == size && bmp.Height == size) px = ToArgb(bmp);
            else
            {
                using (Bitmap t = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(t))
                    {
                        g.Clear(Color.Transparent);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.CompositingQuality = CompositingQuality.HighQuality;
                        float sc = Math.Min((float)size / bmp.Width, (float)size / bmp.Height);
                        float w = bmp.Width * sc, h = bmp.Height * sc;
                        using (ImageAttributes ia = new ImageAttributes())
                        {
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(bmp, new Rectangle((int)Math.Round((size - w) / 2), (int)Math.Round((size - h) / 2), (int)Math.Round(w), (int)Math.Round(h)), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                        }
                    }
                    px = ToArgb(t);
                }
            }
            WinIconLayer l = new WinIconLayer(px, size, size);
            int idx = 0; while (idx < _layers.Count && _layers[idx].Width < size) idx++;
            _layers.Insert(idx, l); return l;
        }

        public WinIconLayer Add(int[] argb, int size)
        {
            Remove(size); WinIconLayer l = new WinIconLayer(argb, size, size);
            int idx = 0; while (idx < _layers.Count && _layers[idx].Width < size) idx++;
            _layers.Insert(idx, l); return l;
        }

        /// <summary>Removes all layers whose width equals size.</summary>
        public bool Remove(int size) { return _layers.RemoveAll(delegate(WinIconLayer l) { return l.Width == size; }) > 0; }
        public bool Remove(WinIconLayer layer) { return _layers.Remove(layer); }
        public void RemoveAt(int index) { _layers.RemoveAt(index); }
        public void Clear() { _layers.Clear(); }

        /// <summary>Keeps only layers with the given sizes (width).</summary>
        public void Keep(params int[] sizes)
        {
            List<int> keep = new List<int>(sizes);
            _layers.RemoveAll(delegate(WinIconLayer l) { return !keep.Contains(l.Width); });
        }
        /// <summary>Keeps only the layers for which the predicate is true.</summary>
        public void Keep(Predicate<WinIconLayer> predicate) { _layers.RemoveAll(delegate(WinIconLayer l) { return !predicate(l); }); }

        public bool Has(int size) { return Find(size) != null; }
        public WinIconLayer Find(int size) { WinIconLayer best = null; foreach (WinIconLayer l in _layers) if (l.Width == size && (best == null || l.BitsPerPixel > best.BitsPerPixel)) best = l; return best; }

        /// <summary>Largest layer, ties resolved by most colours.</summary>
        public WinIconLayer BestLayer()
        {
            WinIconLayer best = null;
            foreach (WinIconLayer l in _layers)
                if (best == null || l.Width > best.Width || (l.Width == best.Width && l.BitsPerPixel > best.BitsPerPixel)) best = l;
            return best;
        }

        // ------------------------------------------------------------ bitmaps
        /// <summary>Biggest layer with the most colours as a new Bitmap (caller disposes).</summary>
        public Bitmap GetBitmap()
        {
            WinIconLayer b = BestLayer(); if (b == null) throw new InvalidOperationException("Icon has no layers.");
            return b.ToBitmap();
        }

        /// <summary>Bitmap of exactly size x size: the stored layer if it exists, otherwise the nearest larger layer (or the biggest) resampled.</summary>
        public Bitmap GetBitmap(int size)
        {
            WinIconLayer l = Find(size);
            if (l != null) return l.ToBitmap();
            WinIconLayer src = null;
            foreach (WinIconLayer c in _layers) if (c.Width > size && (src == null || c.Width < src.Width || (c.Width == src.Width && c.BitsPerPixel > src.BitsPerPixel))) src = c;
            if (src == null) src = BestLayer();
            if (src == null) throw new InvalidOperationException("Icon has no layers.");
            using (Bitmap sb = src.ToBitmap())
            {
                Bitmap r = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(r))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawImage(sb, new Rectangle(0, 0, size, size), 0, 0, sb.Width, sb.Height, GraphicsUnit.Pixel);
                }
                return r;
            }
        }

        /// <summary>System.Drawing.Icon containing all layers.</summary>
        public Icon ToIcon() { return new Icon(new MemoryStream(ToBytes())); }
        /// <summary>System.Drawing.Icon containing only the layer(s) of this size (exact layer, or nearest rendering).</summary>
        public Icon ToIcon(int size)
        {
            WinIcon one = new WinIcon(); WinIconLayer l = Find(size);
            if (l != null) one._layers.Add(l); else using (Bitmap b = GetBitmap(size)) one.Add(b, size);
            return one.ToIcon();
        }

#if !NOWPF
        /// <summary>Biggest / most colourful layer as frozen WPF BitmapSource.</summary>
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource()
        {
            WinIconLayer b = BestLayer(); if (b == null) throw new InvalidOperationException("Icon has no layers.");
            return b.ToBitmapSource();
        }
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource(int size)
        {
            WinIconLayer l = Find(size); if (l != null) return l.ToBitmapSource();
            using (Bitmap b = GetBitmap(size)) return new WinIconLayer(ToArgb(b), size, size).ToBitmapSource();
        }
        public IList<System.Windows.Media.Imaging.BitmapSource> ToBitmapSources()
        {
            List<System.Windows.Media.Imaging.BitmapSource> r = new List<System.Windows.Media.Imaging.BitmapSource>();
            foreach (WinIconLayer l in _layers) r.Add(l.ToBitmapSource());
            return r;
        }
        public static WinIcon FromBitmapSource(System.Windows.Media.Imaging.BitmapSource src, params int[] sizes)
        {
            System.Windows.Media.Imaging.BitmapSource s = src;
            if (s.Format != System.Windows.Media.PixelFormats.Bgra32) s = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            int w = s.PixelWidth, h = s.PixelHeight; int[] px = new int[w * h]; s.CopyPixels(px, w * 4, 0);
            using (Bitmap b = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                BitmapData bd = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), w);
                b.UnlockBits(bd);
                return FromBitmap(b, sizes);
            }
        }
#endif

        // ------------------------------------------------------------ saving
        public void Save(string path) { File.WriteAllBytes(path, ToBytes()); }
        public void Save(Stream s) { byte[] d = ToBytes(); s.Write(d, 0, d.Length); }

        public byte[] ToBytes()
        {
            if (_layers.Count == 0) throw new InvalidOperationException("Icon has no layers.");
            int n = _layers.Count; byte[][] data = new byte[n][];
            for (int i = 0; i < n; i++) data[i] = EncodeLayer(_layers[i]);
            MemoryStream ms = new MemoryStream(); BinaryWriter bw = new BinaryWriter(ms);
            bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)n);
            int off = 6 + 16 * n;
            for (int i = 0; i < n; i++)
            {
                WinIconLayer l = _layers[i];
                bw.Write((byte)(l.Width >= 256 ? 0 : l.Width)); bw.Write((byte)(l.Height >= 256 ? 0 : l.Height));
                bw.Write((byte)(l.BitsPerPixel >= 8 ? 0 : (1 << l.BitsPerPixel)));
                bw.Write((byte)0); bw.Write((ushort)1); bw.Write((ushort)l.BitsPerPixel);
                bw.Write(data[i].Length); bw.Write(off); off += data[i].Length;
            }
            for (int i = 0; i < n; i++) bw.Write(data[i]);
            bw.Flush(); return ms.ToArray();
        }

        byte[] EncodeLayer(WinIconLayer l)
        {
            if (l.Raw != null) return l.Raw;
            int w = l.Width, h = l.Height; int[] px = l.GetPixels();
            using (MemoryStream ms = new MemoryStream())
            {
                if (w >= PngFromSize || h >= PngFromSize)
                {
                    using (Bitmap b = l.ToBitmap()) b.Save(ms, ImageFormat.Png);
                    byte[] png = ms.ToArray(); l.Raw = png; MarkPng(l); return png;
                }
                BinaryWriter bw = new BinaryWriter(ms);
                bw.Write(40); bw.Write(w); bw.Write(h * 2); bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0);
                int maskStride = ((w + 31) / 32) * 4;
                bw.Write(w * h * 4 + maskStride * h); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                for (int y = h - 1; y >= 0; y--) for (int x = 0; x < w; x++) bw.Write(px[y * w + x]);
                byte[] mask = new byte[maskStride * h];
                for (int y = h - 1, r = 0; y >= 0; y--, r++)
                    for (int x = 0; x < w; x++) if (((px[y * w + x] >> 24) & 255) < 128) mask[r * maskStride + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                bw.Write(mask); bw.Flush();
                byte[] dib = ms.ToArray(); l.Raw = dib; return dib;
            }
        }
        static void MarkPng(WinIconLayer l) { }

        // ------------------------------------------------------------ decoding
        internal static int[] ToArgb(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height; int[] px = new int[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try { for (int y = 0; y < h; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * w, w); }
            finally { bmp.UnlockBits(bd); }
            return px;
        }

        internal static int[] DecodeLayer(WinIconLayer l)
        {
            byte[] d = l.Raw; int w = l.Width, h = l.Height;
            if (l.IsPng)
            {
                using (MemoryStream ms = new MemoryStream(d)) using (Bitmap b = new Bitmap(ms))
                {
                    if (b.Width != w || b.Height != h) { }
                    return ToArgb(b);
                }
            }
            int hs = BitConverter.ToInt32(d, 0);
            int bw = BitConverter.ToInt32(d, 4); int bh = Math.Abs(BitConverter.ToInt32(d, 8)) / 2;
            int bpp = BitConverter.ToUInt16(d, 14); int comp = BitConverter.ToInt32(d, 16);
            int used = BitConverter.ToInt32(d, 32);
            if (comp != 0 && comp != 3) throw new NotSupportedException("Compressed icon bitmaps are not supported.");
            if (bw <= 0 || bh <= 0) { bw = w; bh = h; }
            w = bw; h = bh;
            int palCount = bpp <= 8 ? (used > 0 ? used : 1 << bpp) : 0;
            int p = hs; int[] pal = new int[palCount];
            for (int i = 0; i < palCount; i++) { pal[i] = unchecked((int)0xff000000) | (d[p + 2] << 16) | (d[p + 1] << 8) | d[p]; p += 4; }
            if (comp == 3 && hs == 40) p += 12;
            int stride = ((w * bpp + 31) / 32) * 4;
            int[] px = new int[w * h]; bool anyAlpha = false;
            for (int y = 0; y < h; y++)
            {
                int row = p + (h - 1 - y) * stride;
                for (int x = 0; x < w; x++)
                {
                    int c;
                    switch (bpp)
                    {
                        case 32: { int o = row + x * 4; c = (d[o + 3] << 24) | (d[o + 2] << 16) | (d[o + 1] << 8) | d[o]; if (d[o + 3] != 0) anyAlpha = true; break; }
                        case 24: { int o = row + x * 3; c = unchecked((int)0xff000000) | (d[o + 2] << 16) | (d[o + 1] << 8) | d[o]; break; }
                        case 16: { int v = d[row + x * 2] | (d[row + x * 2 + 1] << 8); int r = (v >> 10) & 31, g = (v >> 5) & 31, b = v & 31; c = unchecked((int)0xff000000) | ((r * 255 / 31) << 16) | ((g * 255 / 31) << 8) | (b * 255 / 31); break; }
                        case 8: { int i = d[row + x]; c = i < pal.Length ? pal[i] : unchecked((int)0xff000000); break; }
                        case 4: { int v = d[row + (x >> 1)]; int i = (x & 1) == 0 ? v >> 4 : v & 15; c = i < pal.Length ? pal[i] : unchecked((int)0xff000000); break; }
                        default: { int v = d[row + (x >> 3)]; int i = (v >> (7 - (x & 7))) & 1; c = i < pal.Length ? pal[i] : unchecked((int)0xff000000); break; }
                    }
                    px[y * w + x] = c;
                }
            }
            int maskOff = p + stride * h, mstride = ((w + 31) / 32) * 4;
            bool useMask = bpp != 32 || !anyAlpha;
            if (useMask && maskOff + mstride * h <= d.Length)
                for (int y = 0; y < h; y++)
                {
                    int row = maskOff + (h - 1 - y) * mstride;
                    for (int x = 0; x < w; x++)
                    {
                        bool transparent = ((d[row + (x >> 3)] >> (7 - (x & 7))) & 1) != 0;
                        if (bpp == 32) px[y * w + x] = transparent ? 0 : (px[y * w + x] | unchecked((int)0xff000000));
                        else if (transparent) px[y * w + x] = 0;
                    }
                }
            return px;
        }
    }
}
