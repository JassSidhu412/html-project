// Webp.cs - WebP decoder (lossy+lossless+alpha+animation) and lossy/lossless encoder for .NET Framework 4.x
// No NuGet / native dependencies. Compile with /define:NOWPF to drop the WPF interop.
// Lossy (VP8) probability and quantiser tables come from libwebp (BSD-3-Clause, Copyright 2010 Google Inc.).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ImageLib
{
    public sealed class WebpFrameInfo
    {
        public int X, Y, Width, Height;
        /// <summary>Frame duration in milliseconds.</summary>
        public int Duration;
        /// <summary>True = alpha-blend onto previous canvas, false = overwrite.</summary>
        public bool Blend = true;
        /// <summary>After showing this frame clear its rectangle to transparent.</summary>
        public bool DisposeToBackground;
        internal long Offset;
        internal int Size;
    }

    public sealed class WebpFrame : IDisposable
    {
        public Bitmap Bitmap;
        public int Duration;
        public void Dispose() { if (Bitmap != null) { Bitmap.Dispose(); Bitmap = null; } }
    }

    public sealed class WebpOptions
    {
        /// <summary>0 (fast) .. 9 (smallest). Controls LZ77 search depth.</summary>
        public int Effort = 4;
        /// <summary>True = save as lossy VP8 (alpha is kept losslessly). Default is lossless.</summary>
        public bool Lossy = false;
        /// <summary>Lossy quality 0 (smallest) .. 100 (best). Ignored for lossless.</summary>
        public int Quality = 75;
        /// <summary>Animation loop count, 0 = infinite.</summary>
        public int LoopCount = 0;
    }

    /// <summary>
    /// WebP decoder (lossy VP8 + lossless VP8L + alpha + animation) and lossy/lossless encoder.
    /// No dependencies except System.Drawing (and WPF when NOWPF is not defined).
    /// Like System.Drawing.Bitmap, FromFile(path) keeps the file open (locked for writing)
    /// after reading only the header; call Dispose() to release it. FromFile(path,false) reads
    /// everything into memory and releases the file at once.
    /// </summary>
    public sealed class Webp : IDisposable
    {
        Stream _s;
        readonly object _lock = new object();
        readonly List<WebpFrameInfo> _frames = new List<WebpFrameInfo>();
        int[] _canvas; int _canvasIndex = -1;

        public string FileName { get; private set; }
        public long FileSize { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public bool HasAlpha { get; private set; }
        public bool IsAnimated { get; private set; }
        public bool IsLossless { get; private set; }
        public int LoopCount { get; private set; }
        /// <summary>Background colour from ANIM chunk (ARGB). Not used when rendering (transparent canvas).</summary>
        public int BackgroundColor { get; private set; }
        public int FrameCount { get { return _frames.Count; } }
        public IList<WebpFrameInfo> Frames { get { return _frames.AsReadOnly(); } }
        public int TotalDuration { get { int t = 0; foreach (WebpFrameInfo f in _frames) t += f.Duration; return t; } }

        Webp() { }

        // ------------------------------------------------------------------ opening
        public static Webp FromFile(string path) { return FromFile(path, true); }

        public static Webp FromFile(string path, bool lockFile)
        {
            Stream s;
            if (lockFile) s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            else s = new MemoryStream(File.ReadAllBytes(path));
            try { Webp w = new Webp(); w.FileName = path; w.Open(s); return w; }
            catch { s.Dispose(); throw; }
        }

        public static Webp FromBytes(byte[] data)
        {
            Webp w = new Webp(); w.Open(new MemoryStream(data, false)); return w;
        }

        public static Webp FromStream(Stream stream)
        {
            MemoryStream ms = new MemoryStream();
            byte[] buf = new byte[81920]; int n;
            while ((n = stream.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
            ms.Position = 0;
            Webp w = new Webp(); w.Open(ms); return w;
        }

        /// <summary>Reads only the header; the file is not kept open.</summary>
        public static bool TryGetSize(string path, out int width, out int height)
        {
            width = height = 0;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    Webp w = new Webp(); w.Open(fs, true);
                    width = w.Width; height = w.Height; return true;
                }
            }
            catch { return false; }
        }

        public void Dispose()
        {
            lock (_lock) { if (_s != null) { _s.Dispose(); _s = null; } _canvas = null; }
        }

        byte[] ReadAt(long pos, int count)
        {
            lock (_lock)
            {
                if (_s == null) throw new ObjectDisposedException("Webp");
                if (pos < 0 || pos + count > _s.Length) return null;
                _s.Position = pos;
                byte[] b = new byte[count]; int got = 0;
                while (got < count) { int n = _s.Read(b, got, count - got); if (n <= 0) return null; got += n; }
                return b;
            }
        }

        static int LE16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        static int LE24(byte[] b, int o) { return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16); }
        static long LE32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        static string Id(byte[] b, int o) { return new string(new char[] { (char)b[o], (char)b[o + 1], (char)b[o + 2], (char)b[o + 3] }); }

        void Open(Stream s) { Open(s, false); }

        void Open(Stream s, bool headerOnly)
        {
            _s = s; FileSize = s.Length;
            byte[] h = ReadAt(0, 12);
            if (h == null || Id(h, 0) != "RIFF" || Id(h, 8) != "WEBP") throw new InvalidDataException("Not a WebP file.");
            long riffEnd = Math.Min(FileSize, 8 + LE32(h, 4));
            long pos = 12, stillStart = -1;
            int cw = 0, ch = 0, iw = 0, ih = 0; bool gotDims = false;
            while (pos + 8 <= riffEnd)
            {
                byte[] c = ReadAt(pos, 8); if (c == null) break;
                string id = Id(c, 0); long size = LE32(c, 4); long data = pos + 8;
                if (id == "VP8X")
                {
                    byte[] b = ReadAt(data, 10);
                    if (b != null) { IsAnimated = (b[0] & 2) != 0; HasAlpha = (b[0] & 0x10) != 0; cw = 1 + LE24(b, 4); ch = 1 + LE24(b, 7); }
                }
                else if (id == "ANIM")
                {
                    byte[] b = ReadAt(data, 6);
                    if (b != null) { BackgroundColor = (b[3] << 24) | (b[2] << 16) | (b[1] << 8) | b[0]; LoopCount = LE16(b, 4); }
                }
                else if (id == "ANMF")
                {
                    byte[] b = ReadAt(data, 16);
                    if (b != null)
                    {
                        WebpFrameInfo f = new WebpFrameInfo();
                        f.X = LE24(b, 0) * 2; f.Y = LE24(b, 3) * 2; f.Width = 1 + LE24(b, 6); f.Height = 1 + LE24(b, 9);
                        f.Duration = LE24(b, 12); f.DisposeToBackground = (b[15] & 1) != 0; f.Blend = (b[15] & 2) == 0;
                        f.Offset = data + 16; f.Size = (int)(size - 16);
                        _frames.Add(f);
                        if (_frames.Count == 1 && size >= 16 + 8)
                        {
                            byte[] sc = ReadAt(data + 16, 8);
                            if (sc != null) { IsLossless = Id(sc, 0) == "VP8L"; }
                        }
                    }
                }
                else if ((id == "ALPH" || id == "VP8 " || id == "VP8L") && !IsAnimated)
                {
                    if (stillStart < 0) stillStart = pos;
                    if (id == "ALPH") HasAlpha = true;
                    if (!gotDims && (id == "VP8 " || id == "VP8L"))
                    {
                        byte[] b = ReadAt(data, 10);
                        if (b != null)
                        {
                            if (id == "VP8L")
                            {
                                IsLossless = true;
                                iw = 1 + (b[1] | ((b[2] & 0x3f) << 8));
                                ih = 1 + ((b[2] >> 6) | (b[3] << 2) | ((b[4] & 0xf) << 10));
                                if (((b[4] >> 4) & 1) != 0) HasAlpha = true;
                            }
                            else { iw = LE16(b, 6) & 0x3fff; ih = LE16(b, 8) & 0x3fff; }
                            gotDims = true;
                        }
                    }
                    if (headerOnly && gotDims) break;
                }
                pos = data + size + (size & 1);
            }
            if (IsAnimated)
            {
                if (_frames.Count == 0) throw new InvalidDataException("Animated WebP without frames.");
                Width = cw; Height = ch;
            }
            else
            {
                if (!gotDims) throw new InvalidDataException("WebP image data not found.");
                Width = cw > 0 ? cw : iw; Height = ch > 0 ? ch : ih;
                WebpFrameInfo f = new WebpFrameInfo();
                f.Width = iw; f.Height = ih; f.Offset = stillStart; f.Size = (int)(riffEnd - stillStart);
                _frames.Add(f);
            }
        }

        // ------------------------------------------------------------------ decoding
        int[] DecodeFrame(WebpFrameInfo f, out int w, out int h)
        {
            byte[] r = ReadAt(f.Offset, f.Size);
            if (r == null) throw new InvalidDataException("Truncated WebP file.");
            int pos = 0, alphOff = -1, alphLen = 0;
            while (pos + 8 <= r.Length)
            {
                string id = Id(r, pos); int size = (int)LE32(r, pos + 4); int data = pos + 8;
                if (size < 0 || data + size > r.Length) size = r.Length - data;
                if (id == "ALPH") { alphOff = data; alphLen = size; }
                else if (id == "VP8L") return WebpVp8l.Decode(r, data, size, out w, out h);
                else if (id == "VP8 ") return WebpVp8.Decode(r, data, size, alphOff, alphLen, out w, out h);
                pos = data + size + (size & 1);
            }
            throw new InvalidDataException("No image data in frame.");
        }

        /// <summary>Straight (non-premultiplied) ARGB pixels of the composed canvas for the given frame.</summary>
        public int[] GetPixels(int index)
        {
            if (index < 0 || index >= _frames.Count) throw new ArgumentOutOfRangeException("index");
            lock (_lock)
            {
                int w, h;
                if (!IsAnimated)
                {
                    int[] px = DecodeFrame(_frames[0], out w, out h);
                    if (w == Width && h == Height) return px;
                    int[] c = new int[Width * Height];
                    for (int y = 0; y < Math.Min(h, Height); y++) Array.Copy(px, y * w, c, y * Width, Math.Min(w, Width));
                    return c;
                }
                if (_canvas == null || index < _canvasIndex)
                { _canvas = new int[Width * Height]; _canvasIndex = -1; }
                if (index == _canvasIndex) return (int[])_canvas.Clone();
                for (int i = _canvasIndex + 1; i <= index; i++)
                {
                    if (i > 0)
                    {
                        WebpFrameInfo p = _frames[i - 1];
                        if (p.DisposeToBackground) ClearRect(p);
                    }
                    WebpFrameInfo f = _frames[i];
                    int[] px = DecodeFrame(f, out w, out h);
                    for (int y = 0; y < h; y++)
                    {
                        int cy = f.Y + y; if (cy >= Height) break;
                        for (int x = 0; x < w; x++)
                        {
                            int cx = f.X + x; if (cx >= Width) break;
                            int s = px[y * w + x], di = cy * Width + cx;
                            _canvas[di] = f.Blend ? BlendPixel(s, _canvas[di]) : s;
                        }
                    }
                    _canvasIndex = i;
                }
                return (int[])_canvas.Clone();
            }
        }

        void ClearRect(WebpFrameInfo f)
        {
            for (int y = f.Y; y < Math.Min(Height, f.Y + f.Height); y++)
                for (int x = f.X; x < Math.Min(Width, f.X + f.Width); x++) _canvas[y * Width + x] = 0;
        }

        static int BlendPixel(int src, int dst)
        {
            int sa = (src >> 24) & 255;
            if (sa == 255) return src;
            if (sa == 0) return dst;
            int da = (dst >> 24) & 255;
            if (da == 0) return src;
            int oa = sa + da * (255 - sa) / 255;
            if (oa == 0) return 0;
            int r = ((((src >> 16) & 255) * sa * 255) + (((dst >> 16) & 255) * da * (255 - sa))) / (oa * 255);
            int g = ((((src >> 8) & 255) * sa * 255) + (((dst >> 8) & 255) * da * (255 - sa))) / (oa * 255);
            int b = (((src & 255) * sa * 255) + ((dst & 255) * da * (255 - sa))) / (oa * 255);
            return (oa << 24) | (Math.Min(r, 255) << 16) | (Math.Min(g, 255) << 8) | Math.Min(b, 255);
        }

        /// <summary>Decodes a frame (composed on the full canvas) to a 32bpp ARGB Bitmap. Caller disposes.</summary>
        public Bitmap GetBitmap(int frameIndex) { return ArgbToBitmap(GetPixels(frameIndex), Width, Height); }
        public Bitmap ToBitmap() { return GetBitmap(0); }
        public static implicit operator Bitmap(Webp w) { return w.ToBitmap(); }

        /// <summary>Enumerates all frames as bitmaps (caller disposes each WebpFrame).</summary>
        public IEnumerable<WebpFrame> GetFrames()
        {
            for (int i = 0; i < FrameCount; i++)
            {
                WebpFrame f = new WebpFrame(); f.Bitmap = GetBitmap(i); f.Duration = _frames[i].Duration; yield return f;
            }
        }

        public static Bitmap Load(string path) { using (Webp w = FromFile(path, false)) return w.ToBitmap(); }

        public static Bitmap ArgbToBitmap(int[] px, int w, int h)
        {
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (bd.Stride == w * 4) Marshal.Copy(px, 0, bd.Scan0, w * h);
                else for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), w);
            }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        public static int[] BitmapToArgb(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height; int[] px = new int[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (bd.Stride == w * 4) Marshal.Copy(bd.Scan0, px, 0, w * h);
                else for (int y = 0; y < h; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * w, w);
            }
            finally { bmp.UnlockBits(bd); }
            return px;
        }

        // ------------------------------------------------------------------ encoding
        public static byte[] Encode(Bitmap bmp) { return Encode(bmp, null); }
        public static byte[] Encode(Bitmap bmp, WebpOptions opt)
        { return EncodeArgb(BitmapToArgb(bmp), bmp.Width, bmp.Height, opt); }

        public static byte[] EncodeArgb(int[] argb, int w, int h, WebpOptions opt)
        {
            if (opt == null) opt = new WebpOptions();
            if (w < 1 || h < 1 || w > 16383 || h > 16383) throw new ArgumentException("WebP size must be 1..16383.");
            byte[] alph = null, image;
            if (opt.Lossy) image = WebpVp8.Encode(argb, w, h, opt.Quality, opt.Effort, out alph);
            else { bool a; image = WebpVp8lEnc.Encode(argb, w, h, opt.Effort, out a); }
            MemoryStream ms = new MemoryStream();
            BinaryWriter bw = new BinaryWriter(ms);
            bw.Write(0x46464952); bw.Write(0); bw.Write(0x50424557);
            if (alph != null)
            {
                byte[] vp8x = new byte[10]; vp8x[0] = 0x10; // alpha
                Put24(vp8x, 4, w - 1); Put24(vp8x, 7, h - 1);
                WriteChunk(bw, "VP8X", vp8x);
                WriteChunk(bw, "ALPH", alph);
            }
            WriteChunk(bw, opt.Lossy ? "VP8 " : "VP8L", image);
            long end = ms.Position; ms.Position = 4; bw.Write((int)(end - 8)); bw.Flush();
            return ms.ToArray();
        }

        /// <summary>Encodes an animation (lossy or lossless frames, full canvas). Durations in ms.</summary>
        public static byte[] EncodeAnimated(IList<Bitmap> frames, IList<int> durationsMs, WebpOptions opt)
        {
            if (frames == null || frames.Count == 0) throw new ArgumentException("No frames.");
            if (opt == null) opt = new WebpOptions();
            int w = frames[0].Width, h = frames[0].Height;
            MemoryStream ms = new MemoryStream();
            BinaryWriter bw = new BinaryWriter(ms);
            bw.Write(0x46464952); bw.Write(0); bw.Write(0x50424557);
            byte[] vp8x = new byte[10]; vp8x[0] = 0x12; // animation + alpha
            Put24(vp8x, 4, w - 1); Put24(vp8x, 7, h - 1);
            WriteChunk(bw, "VP8X", vp8x);
            byte[] anim = new byte[6]; anim[4] = (byte)opt.LoopCount; anim[5] = (byte)(opt.LoopCount >> 8);
            WriteChunk(bw, "ANIM", anim);
            for (int i = 0; i < frames.Count; i++)
            {
                Bitmap f = frames[i];
                int[] px = BitmapToArgb(f);
                int fw = f.Width, fh = f.Height;
                if (fw != w || fh != h) { using (Bitmap t = new Bitmap(w, h, PixelFormat.Format32bppArgb)) { using (Graphics g = Graphics.FromImage(t)) g.DrawImage(f, 0, 0, w, h); px = BitmapToArgb(t); } }
                byte[] alph = null, image;
                if (opt.Lossy) image = WebpVp8.Encode(px, w, h, opt.Quality, opt.Effort, out alph);
                else { bool a; image = WebpVp8lEnc.Encode(px, w, h, opt.Effort, out a); }
                MemoryStream sub = new MemoryStream(); BinaryWriter sw = new BinaryWriter(sub);
                byte[] hd = new byte[16];
                Put24(hd, 6, w - 1); Put24(hd, 9, h - 1);
                int dur = (durationsMs != null && i < durationsMs.Count) ? Math.Max(0, durationsMs[i]) : 100;
                Put24(hd, 12, dur); hd[15] = 2; // no blend, no dispose
                sw.Write(hd);
                if (alph != null) WriteChunk(sw, "ALPH", alph);
                WriteChunk(sw, opt.Lossy ? "VP8 " : "VP8L", image); sw.Flush();
                WriteChunk(bw, "ANMF", sub.ToArray());
            }
            long end = ms.Position; ms.Position = 4; bw.Write((int)(end - 8)); bw.Flush();
            return ms.ToArray();
        }

        static void Put24(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); }
        static void WriteChunk(BinaryWriter bw, string id, byte[] data)
        {
            bw.Write((byte)id[0]); bw.Write((byte)id[1]); bw.Write((byte)id[2]); bw.Write((byte)id[3]);
            bw.Write(data.Length); bw.Write(data); if ((data.Length & 1) != 0) bw.Write((byte)0);
        }

        public static void Save(Bitmap bmp, string filename) { Save(bmp, filename, null); }
        public static void Save(Bitmap bmp, string filename, WebpOptions opt)
        {
            byte[] data;
            Bitmap[] frames; int[] dur;
            if (ExtractAnimation(bmp, out frames, out dur))
            {
                try { data = EncodeAnimated(frames, dur, opt); }
                finally { foreach (Bitmap f in frames) f.Dispose(); }
            }
            else data = Encode(bmp, opt);
            File.WriteAllBytes(filename, data);
        }

        /// <summary>Saves as lossy WebP. quality: 0..100. Animated GIF becomes animated WebP.</summary>
        public static void SaveLossy(Bitmap bmp, string filename, int quality)
        { Save(bmp, filename, new WebpOptions { Lossy = true, Quality = quality }); }
        public static byte[] EncodeLossy(Bitmap bmp, int quality)
        { return Encode(bmp, new WebpOptions { Lossy = true, Quality = quality }); }

        /// <summary>Multi-frame GDI+ images (animated GIF) -> list of frame copies.</summary>
        static bool ExtractAnimation(Bitmap bmp, out Bitmap[] frames, out int[] durations)
        {
            frames = null; durations = null;
            try
            {
                bool hasTime = false;
                foreach (Guid g in bmp.FrameDimensionsList) if (g == FrameDimension.Time.Guid) hasTime = true;
                if (!hasTime) return false;
                int n = bmp.GetFrameCount(FrameDimension.Time);
                if (n < 2) return false;
                int[] d = new int[n];
                try
                {
                    PropertyItem pi = bmp.GetPropertyItem(0x5100);
                    for (int i = 0; i < n && (i * 4 + 3) < pi.Value.Length; i++) d[i] = BitConverter.ToInt32(pi.Value, i * 4) * 10;
                }
                catch { for (int i = 0; i < n; i++) d[i] = 100; }
                Bitmap[] fr = new Bitmap[n];
                for (int i = 0; i < n; i++)
                {
                    bmp.SelectActiveFrame(FrameDimension.Time, i);
                    Bitmap c = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(c)) { g.Clear(Color.Transparent); g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height); }
                    fr[i] = c; if (d[i] <= 0) d[i] = 100;
                }
                bmp.SelectActiveFrame(FrameDimension.Time, 0);
                frames = fr; durations = d; return true;
            }
            catch { return false; }
        }

#if !NOWPF
        // ------------------------------------------------------------------ WPF interop
        /// <summary>Frozen Bgra32 BitmapSource built straight from the decoded pixels (no System.Drawing round trip).</summary>
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource() { return ToBitmapSource(0); }
        public System.Windows.Media.Imaging.BitmapSource ToBitmapSource(int frameIndex)
        {
            int[] px = GetPixels(frameIndex);
            System.Windows.Media.Imaging.BitmapSource bs = System.Windows.Media.Imaging.BitmapSource.Create(Width, Height, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, px, Width * 4);
            bs.Freeze(); return bs;
        }

        public static int[] BitmapSourceToArgb(System.Windows.Media.Imaging.BitmapSource src, out int w, out int h)
        {
            System.Windows.Media.Imaging.BitmapSource s = src;
            if (s.Format != System.Windows.Media.PixelFormats.Bgra32)
                s = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            w = s.PixelWidth; h = s.PixelHeight;
            int[] px = new int[w * h]; s.CopyPixels(px, w * 4, 0); return px;
        }

        public static byte[] Encode(System.Windows.Media.Imaging.BitmapSource src, WebpOptions opt)
        { int w, h; int[] px = BitmapSourceToArgb(src, out w, out h); return EncodeArgb(px, w, h, opt); }

        public static byte[] EncodeAnimated(IList<System.Windows.Media.Imaging.BitmapSource> frames, IList<int> durationsMs, WebpOptions opt)
        {
            List<Bitmap> bl = new List<Bitmap>();
            try
            {
                foreach (System.Windows.Media.Imaging.BitmapSource f in frames) { int w, h; int[] px = BitmapSourceToArgb(f, out w, out h); bl.Add(ArgbToBitmap(px, w, h)); }
                return EncodeAnimated(bl, durationsMs, opt);
            }
            finally { foreach (Bitmap b in bl) b.Dispose(); }
        }
#endif
    }

    public static class WebpExtensions
    {
        /// <summary>Saves as WebP (lossless). Multi-frame images (animated GIF) are saved as animated WebP.</summary>
        public static void SaveWebp(this Bitmap bmp, string filename) { Webp.Save(bmp, filename, null); }
        public static void SaveWebp(this Bitmap bmp, string filename, WebpOptions options) { Webp.Save(bmp, filename, options); }
        public static void SaveWebpLossy(this Bitmap bmp, string filename, int quality) { Webp.SaveLossy(bmp, filename, quality); }
        public static void SaveWebp(this Bitmap bmp, Stream stream)
        {
            byte[] d = Webp.Encode(bmp); stream.Write(d, 0, d.Length);
        }
        public static void SaveWebp(this IList<Bitmap> frames, string filename, int frameDurationMs)
        {
            int[] d = new int[frames.Count]; for (int i = 0; i < d.Length; i++) d[i] = frameDurationMs;
            File.WriteAllBytes(filename, Webp.EncodeAnimated(frames, d, null));
        }
        public static void SaveWebp(this IList<Bitmap> frames, string filename, IList<int> durationsMs, WebpOptions options)
        { File.WriteAllBytes(filename, Webp.EncodeAnimated(frames, durationsMs, options)); }
#if !NOWPF
        public static void SaveWebpLossy(this System.Windows.Media.Imaging.BitmapSource image, string filename, int quality)
        { File.WriteAllBytes(filename, Webp.Encode(image, new WebpOptions { Lossy = true, Quality = quality })); }
        public static void SaveWebp(this System.Windows.Media.Imaging.BitmapSource image, string filename)
        { File.WriteAllBytes(filename, Webp.Encode(image, null)); }
        public static void SaveWebp(this IList<System.Windows.Media.Imaging.BitmapSource> frames, string filename, int frameDurationMs)
        {
            int[] d = new int[frames.Count]; for (int i = 0; i < d.Length; i++) d[i] = frameDurationMs;
            File.WriteAllBytes(filename, Webp.EncodeAnimated(frames, d, null));
        }
#endif
    }

    internal static class WebpTables
    {
        internal static readonly byte[] CoeffsProba0 = {128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,253,136,254,255,228,219,128,128,128,128,128,189,129,242,255,227,213,255,219,128,128,128,106,126,227,252,214,209,255,255,128,128,128,1,98,248,255,236,226,255,255,128,128,128,181,133,238,254,221,234,255,154,128,128,128,78,134,202,247,198,180,255,219,128,128,128,1,185,249,255,243,255,128,128,128,128,128,184,150,247,255,236,224,128,128,128,128,128,77,110,216,255,236,230,128,128,128,128,128,1,101,251,255,241,255,128,128,128,128,128,170,139,241,252,236,209,255,255,128,128,128,37,116,196,243,228,255,255,255,128,128,128,1,204,254,255,245,255,128,128,128,128,128,207,160,250,255,238,128,128,128,128,128,128,102,103,231,255,211,171,128,128,128,128,128,1,152,252,255,240,255,128,128,128,128,128,177,135,243,255,234,225,128,128,128,128,128,80,129,211,255,194,224,128,128,128,128,128,1,1,255,128,128,128,128,128,128,128,128,246,1,255,128,128,128,128,128,128,128,128,255,128,128,128,128,128,128,128,128,128,128,198,35,237,223,193,187,162,160,145,155,62,131,45,198,221,172,176,220,157,252,221,1,68,47,146,208,149,167,221,162,255,223,128,1,149,241,255,221,224,255,255,128,128,128,184,141,234,253,222,220,255,199,128,128,128,81,99,181,242,176,190,249,202,255,255,128,1,129,232,253,214,197,242,196,255,255,128,99,121,210,250,201,198,255,202,128,128,128,23,91,163,242,170,187,247,210,255,255,128,1,200,246,255,234,255,128,128,128,128,128,109,178,241,255,231,245,255,255,128,128,128,44,130,201,253,205,192,255,255,128,128,128,1,132,239,251,219,209,255,165,128,128,128,94,136,225,251,218,190,255,255,128,128,128,22,100,174,245,186,161,255,199,128,128,128,1,182,249,255,232,235,128,128,128,128,128,124,143,241,255,227,234,128,128,128,128,128,35,77,181,251,193,211,255,205,128,128,128,1,157,247,255,236,231,255,255,128,128,128,121,141,235,255,225,227,255,255,128,128,128,45,99,188,251,195,217,255,224,128,128,128,1,1,251,255,213,255,128,128,128,128,128,203,1,248,255,255,128,128,128,128,128,128,137,1,177,255,224,255,128,128,128,128,128,253,9,248,251,207,208,255,192,128,128,128,175,13,224,243,193,185,249,198,255,255,128,73,17,171,221,161,179,236,167,255,234,128,1,95,247,253,212,183,255,255,128,128,128,239,90,244,250,211,209,255,255,128,128,128,155,77,195,248,188,195,255,255,128,128,128,1,24,239,251,218,219,255,205,128,128,128,201,51,219,255,196,186,128,128,128,128,128,69,46,190,239,201,218,255,228,128,128,128,1,191,251,255,255,128,128,128,128,128,128,223,165,249,255,213,255,128,128,128,128,128,141,124,248,255,255,128,128,128,128,128,128,1,16,248,255,255,128,128,128,128,128,128,190,36,230,255,236,255,128,128,128,128,128,149,1,255,128,128,128,128,128,128,128,128,1,226,255,128,128,128,128,128,128,128,128,247,192,255,128,128,128,128,128,128,128,128,240,128,255,128,128,128,128,128,128,128,128,1,134,252,255,255,128,128,128,128,128,128,213,62,250,255,255,128,128,128,128,128,128,55,93,255,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,128,202,24,213,235,186,191,220,160,240,175,255,126,38,182,232,169,184,228,174,255,187,128,61,46,138,219,151,178,240,170,255,216,128,1,112,230,250,199,191,247,159,255,255,128,166,109,228,252,211,215,255,174,128,128,128,39,77,162,232,172,180,245,178,255,255,128,1,52,220,246,198,199,249,220,255,255,128,124,74,191,243,183,193,250,221,255,255,128,24,71,130,219,154,170,243,182,255,255,128,1,182,225,249,219,240,255,224,128,128,128,149,150,226,252,216,205,255,171,128,128,128,28,108,170,242,183,194,254,223,255,255,128,1,81,230,252,204,203,255,192,128,128,128,123,102,209,247,188,196,255,233,128,128,128,20,95,153,243,164,173,255,203,128,128,128,1,222,248,255,216,213,128,128,128,128,128,168,175,246,252,235,205,255,255,128,128,128,47,116,215,255,211,212,255,255,128,128,128,1,121,236,253,212,214,255,255,128,128,128,141,84,213,252,201,202,255,219,128,128,128,42,80,160,240,162,185,255,205,128,128,128,1,1,255,128,128,128,128,128,128,128,128,244,1,255,128,128,128,128,128,128,128,128,238,1,255,128,128,128,128,128,128,128,128};
        internal static readonly byte[] CoeffsUpdateProba = {255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,176,246,255,255,255,255,255,255,255,255,255,223,241,252,255,255,255,255,255,255,255,255,249,253,253,255,255,255,255,255,255,255,255,255,244,252,255,255,255,255,255,255,255,255,234,254,254,255,255,255,255,255,255,255,255,253,255,255,255,255,255,255,255,255,255,255,255,246,254,255,255,255,255,255,255,255,255,239,253,254,255,255,255,255,255,255,255,255,254,255,254,255,255,255,255,255,255,255,255,255,248,254,255,255,255,255,255,255,255,255,251,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,253,254,255,255,255,255,255,255,255,255,251,254,254,255,255,255,255,255,255,255,255,254,255,254,255,255,255,255,255,255,255,255,255,254,253,255,254,255,255,255,255,255,255,250,255,254,255,254,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,217,255,255,255,255,255,255,255,255,255,255,225,252,241,253,255,255,254,255,255,255,255,234,250,241,250,253,255,253,254,255,255,255,255,254,255,255,255,255,255,255,255,255,255,223,254,254,255,255,255,255,255,255,255,255,238,253,254,254,255,255,255,255,255,255,255,255,248,254,255,255,255,255,255,255,255,255,249,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,253,255,255,255,255,255,255,255,255,255,247,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,253,254,255,255,255,255,255,255,255,255,252,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,254,254,255,255,255,255,255,255,255,255,253,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,254,253,255,255,255,255,255,255,255,255,250,255,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,186,251,250,255,255,255,255,255,255,255,255,234,251,244,254,255,255,255,255,255,255,255,251,251,243,253,254,255,254,255,255,255,255,255,253,254,255,255,255,255,255,255,255,255,236,253,254,255,255,255,255,255,255,255,255,251,253,253,254,254,255,255,255,255,255,255,255,254,254,255,255,255,255,255,255,255,255,254,254,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,254,254,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,248,255,255,255,255,255,255,255,255,255,255,250,254,252,254,255,255,255,255,255,255,255,248,254,249,253,255,255,255,255,255,255,255,255,253,253,255,255,255,255,255,255,255,255,246,253,253,255,255,255,255,255,255,255,255,252,254,251,254,254,255,255,255,255,255,255,255,254,252,255,255,255,255,255,255,255,255,248,254,253,255,255,255,255,255,255,255,255,253,255,254,254,255,255,255,255,255,255,255,255,251,254,255,255,255,255,255,255,255,255,245,251,254,255,255,255,255,255,255,255,255,253,253,254,255,255,255,255,255,255,255,255,255,251,253,255,255,255,255,255,255,255,255,252,253,254,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,252,255,255,255,255,255,255,255,255,255,249,255,254,255,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,253,255,255,255,255,255,255,255,255,250,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,254,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255,255};
        internal static readonly byte[] BModesProba = {231,120,48,89,115,113,120,152,112,152,179,64,126,170,118,46,70,95,175,69,143,80,85,82,72,155,103,56,58,10,171,218,189,17,13,152,114,26,17,163,44,195,21,10,173,121,24,80,195,26,62,44,64,85,144,71,10,38,171,213,144,34,26,170,46,55,19,136,160,33,206,71,63,20,8,114,114,208,12,9,226,81,40,11,96,182,84,29,16,36,134,183,89,137,98,101,106,165,148,72,187,100,130,157,111,32,75,80,66,102,167,99,74,62,40,234,128,41,53,9,178,241,141,26,8,107,74,43,26,146,73,166,49,23,157,65,38,105,160,51,52,31,115,128,104,79,12,27,217,255,87,17,7,87,68,71,44,114,51,15,186,23,47,41,14,110,182,183,21,17,194,66,45,25,102,197,189,23,18,22,88,88,147,150,42,46,45,196,205,43,97,183,117,85,38,35,179,61,39,53,200,87,26,21,43,232,171,56,34,51,104,114,102,29,93,77,39,28,85,171,58,165,90,98,64,34,22,116,206,23,34,43,166,73,107,54,32,26,51,1,81,43,31,68,25,106,22,64,171,36,225,114,34,19,21,102,132,188,16,76,124,62,18,78,95,85,57,50,48,51,193,101,35,159,215,111,89,46,111,60,148,31,172,219,228,21,18,111,112,113,77,85,179,255,38,120,114,40,42,1,196,245,209,10,25,109,88,43,29,140,166,213,37,43,154,61,63,30,155,67,45,68,1,209,100,80,8,43,154,1,51,26,71,142,78,78,16,255,128,34,197,171,41,40,5,102,211,183,4,1,221,51,50,17,168,209,192,23,25,82,138,31,36,171,27,166,38,44,229,67,87,58,169,82,115,26,59,179,63,59,90,180,59,166,93,73,154,40,40,21,116,143,209,34,39,175,47,15,16,183,34,223,49,45,183,46,17,33,183,6,98,15,32,183,57,46,22,24,128,1,54,17,37,65,32,73,115,28,128,23,128,205,40,3,9,115,51,192,18,6,223,87,37,9,115,59,77,64,21,47,104,55,44,218,9,54,53,130,226,64,90,70,205,40,41,23,26,57,54,57,112,184,5,41,38,166,213,30,34,26,133,152,116,10,32,134,39,19,53,221,26,114,32,73,255,31,9,65,234,2,15,1,118,73,75,32,12,51,192,255,160,43,51,88,31,35,67,102,85,55,186,85,56,21,23,111,59,205,45,37,192,55,38,70,124,73,102,1,34,98,125,98,42,88,104,85,117,175,82,95,84,53,89,128,100,113,101,45,75,79,123,47,51,128,81,171,1,57,17,5,71,102,57,53,41,49,38,33,13,121,57,73,26,1,85,41,10,67,138,77,110,90,47,114,115,21,2,10,102,255,166,23,6,101,29,16,10,85,128,101,196,26,57,18,10,102,102,213,34,20,43,117,20,15,36,163,128,68,1,26,102,61,71,37,34,53,31,243,192,69,60,71,38,73,119,28,222,37,68,45,128,34,1,47,11,245,171,62,17,19,70,146,85,55,62,70,37,43,37,154,100,163,85,160,1,63,9,92,136,28,64,32,201,85,75,15,9,9,64,255,184,119,16,86,6,28,5,64,255,25,248,1,56,8,17,132,137,255,55,116,128,58,15,20,82,135,57,26,121,40,164,50,31,137,154,133,25,35,218,51,103,44,131,131,123,31,6,158,86,40,64,135,148,224,45,183,128,22,26,17,131,240,154,14,1,209,45,16,21,91,64,222,7,1,197,56,21,39,155,60,138,23,102,213,83,12,13,54,192,255,68,47,28,85,26,85,85,128,128,32,146,171,18,11,7,63,144,171,4,4,246,35,27,10,146,174,171,12,26,128,190,80,35,99,180,80,126,54,45,85,126,47,87,176,51,41,20,32,101,75,128,139,118,146,116,128,85,56,41,15,176,236,85,37,9,62,71,30,17,119,118,255,17,18,138,101,38,60,138,55,70,43,26,142,146,36,19,30,171,255,97,27,20,138,45,61,62,219,1,81,188,64,32,41,20,117,151,142,20,21,163,112,19,12,61,195,128,48,4,24};
        internal static readonly short[] DcTable = {4,5,6,7,8,9,10,10,11,12,13,14,15,16,17,17,18,19,20,20,21,21,22,22,23,23,24,25,25,26,27,28,29,30,31,32,33,34,35,36,37,37,38,39,40,41,42,43,44,45,46,46,47,48,49,50,51,52,53,54,55,56,57,58,59,60,61,62,63,64,65,66,67,68,69,70,71,72,73,74,75,76,76,77,78,79,80,81,82,83,84,85,86,87,88,89,91,93,95,96,98,100,101,102,104,106,108,110,112,114,116,118,122,124,126,128,130,132,134,136,138,140,143,145,148,151,154,157};
        internal static readonly short[] AcTable = {4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,60,62,64,66,68,70,72,74,76,78,80,82,84,86,88,90,92,94,96,98,100,102,104,106,108,110,112,114,116,119,122,125,128,131,134,137,140,143,146,149,152,155,158,161,164,167,170,173,177,181,185,189,193,197,201,205,209,213,217,221,225,229,234,239,245,249,254,259,264,269,274,279,284};
        internal static readonly byte[] CodeToPlane = {24,7,23,25,40,6,39,41,22,26,38,42,56,5,55,57,21,27,54,58,37,43,72,4,71,73,20,28,53,59,70,74,36,44,88,69,75,52,60,3,87,89,19,29,86,90,35,45,68,76,85,91,51,61,104,2,103,105,18,30,102,106,34,46,84,92,67,77,101,107,50,62,120,1,119,121,83,93,17,31,100,108,66,78,118,122,33,47,117,123,49,63,99,109,82,94,0,116,124,65,79,16,32,98,110,48,115,125,81,95,64,114,126,97,111,80,113,127,96,112};
    }

    // ====================================================================== VP8L decoder
    internal sealed class WebpBitReader
    {
        readonly byte[] d; int pos; readonly int end; ulong val; int nb; public int Zeros;
        public WebpBitReader(byte[] data, int off, int len) { d = data; pos = off; end = off + len; }
        void Fill()
        {
            while (nb <= 32)
            {
                if (pos < end) val |= (ulong)d[pos++] << nb; else Zeros++;
                nb += 8;
            }
        }
        public int Bits(int n)
        {
            if (n == 0) return 0;
            if (nb < n) Fill();
            int r = (int)(val & ((1UL << n) - 1)); val >>= n; nb -= n; return r;
        }
        public bool Eos { get { return Zeros > 8; } }
        public int Symbol(int[] tab)
        {
            if (nb < 32) Fill();
            int e = tab[(int)(val & 0xff)];
            if (e >= 0x40000000)
            {
                int sb = (e >> 24) & 0x3f; int off = e & 0xffffff;
                val >>= 8; nb -= 8;
                e = tab[off + (int)(val & ((1UL << sb) - 1))];
            }
            int l = (e >> 16) & 0xff; val >>= l; nb -= l; return e & 0xffff;
        }
    }

    internal static class WebpHuff
    {
        static int Rev(int code, int len) { int r = 0; for (int i = 0; i < len; i++) { r = (r << 1) | (code & 1); code >>= 1; } return r; }

        /// <summary>Two-level lookup table (8 root bits). Entry = (len&lt;&lt;16)|symbol, or 0x40000000|(subBits&lt;&lt;24)|offset.</summary>
        public static int[] Build(int[] lens, int n)
        {
            int[] cnt = new int[16]; int used = 0, single = -1;
            for (int i = 0; i < n; i++) if (lens[i] > 0) { cnt[lens[i]]++; used++; single = i; }
            if (used == 0) throw new InvalidDataException("Empty Huffman code.");
            if (used == 1) { int[] t1 = new int[256]; for (int i = 0; i < 256; i++) t1[i] = single; return t1; }
            int[] next = new int[16]; int code = 0;
            for (int l = 1; l < 16; l++) { code = (code + cnt[l - 1]) << 1; if (l == 1) code = 0; next[l] = code; if (code + cnt[l] > (1 << l)) throw new InvalidDataException("Bad Huffman code."); }
            int[] rev = new int[n]; int[] sub = new int[256];
            for (int i = 0; i < n; i++)
            {
                int l = lens[i]; if (l == 0) continue;
                rev[i] = Rev(next[l]++, l);
                if (l > 8) { int p = rev[i] & 255; if (l - 8 > sub[p]) sub[p] = l - 8; }
            }
            int total = 256; int[] off = new int[256];
            for (int p = 0; p < 256; p++) if (sub[p] > 0) { off[p] = total; total += 1 << sub[p]; }
            int[] tab = new int[total];
            for (int p = 0; p < 256; p++) if (sub[p] > 0) tab[p] = 0x40000000 | (sub[p] << 24) | off[p];
            for (int i = 0; i < n; i++)
            {
                int l = lens[i]; if (l == 0) continue;
                if (l <= 8) { for (int k = rev[i]; k < 256; k += 1 << l) tab[k] = (l << 16) | i; }
                else
                {
                    int p = rev[i] & 255; int sb = sub[p]; int hi = rev[i] >> 8; int ll = l - 8;
                    for (int k = hi; k < (1 << sb); k += 1 << ll) tab[off[p] + k] = (ll << 16) | i;
                }
            }
            return tab;
        }
    }

    internal static class WebpVp8l
    {
        sealed class Tf { public int Type, Bits, XSize, YSize; public int[] Data; }
        static readonly int[] CLOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        public static readonly byte[] CodeToPlane;
        static readonly int[] AlphabetBase = { 256 + 24, 256, 256, 256, 40 };

        static WebpVp8l() { CodeToPlane = WebpTables.CodeToPlane; }

        static int DivUp(int a, int b) { return (a + b - 1) / b; }

        public static int[] Decode(byte[] d, int off, int len, out int w, out int h)
        {
            if (len < 5 || d[off] != 0x2f) throw new InvalidDataException("Bad VP8L signature.");
            WebpBitReader br = new WebpBitReader(d, off + 1, len - 1);
            w = br.Bits(14) + 1; h = br.Bits(14) + 1; br.Bits(1); if (br.Bits(3) != 0) throw new InvalidDataException("Bad VP8L version.");
            int fx;
            int[] px = DecodeImageStream(br, w, h, true, out fx);
            for (int i = 0; i < px.Length; i++) { }
            return px;
        }

        /// <summary>Alpha-plane stream: headerless VP8L, alpha taken from the green channel.</summary>
        public static byte[] DecodeAlpha(byte[] d, int off, int len, int w, int h)
        {
            WebpBitReader br = new WebpBitReader(d, off, len);
            int fx; int[] px = DecodeImageStream(br, w, h, true, out fx);
            byte[] a = new byte[w * h]; for (int i = 0; i < a.Length; i++) a[i] = (byte)(px[i] >> 8);
            return a;
        }

        static int[] ReadCode(WebpBitReader br, int alphabet)
        {
            int[] lens = new int[alphabet];
            if (br.Bits(1) == 1)
            {
                int ns = br.Bits(1) + 1; int first8 = br.Bits(1);
                int s = br.Bits(first8 == 0 ? 1 : 8); lens[s] = 1;
                if (ns == 2) { s = br.Bits(8); lens[s] = 1; }
                if (lens.Length <= 0) throw new InvalidDataException();
            }
            else
            {
                int[] cl = new int[19]; int num = br.Bits(4) + 4;
                if (num > 19) throw new InvalidDataException();
                for (int i = 0; i < num; i++) cl[CLOrder[i]] = br.Bits(3);
                int[] ct = WebpHuff.Build(cl, 19);
                int maxSym;
                if (br.Bits(1) == 1) { int lb = 2 + 2 * br.Bits(3); maxSym = 2 + br.Bits(lb); } else maxSym = alphabet;
                int sym = 0, prev = 8;
                while (sym < alphabet)
                {
                    if (maxSym-- == 0) break;
                    int c = br.Symbol(ct);
                    if (c < 16) { lens[sym++] = c; if (c != 0) prev = c; }
                    else
                    {
                        int rep, val = 0;
                        if (c == 16) { rep = 3 + br.Bits(2); val = prev; }
                        else if (c == 17) rep = 3 + br.Bits(3);
                        else rep = 11 + br.Bits(7);
                        if (sym + rep > alphabet) throw new InvalidDataException("Bad code lengths.");
                        while (rep-- > 0) lens[sym++] = val;
                    }
                    if (br.Eos) throw new InvalidDataException("Truncated VP8L.");
                }
            }
            return WebpHuff.Build(lens, alphabet);
        }

        static int[] DecodeImageStream(WebpBitReader br, int xsize, int ysize, bool level0, out int finalX)
        {
            List<Tf> tfs = null; int curX = xsize;
            if (level0)
            {
                tfs = new List<Tf>(); int mask = 0;
                while (br.Bits(1) == 1)
                {
                    int type = br.Bits(2);
                    if (((mask >> type) & 1) != 0) throw new InvalidDataException("Duplicate transform.");
                    mask |= 1 << type;
                    Tf t = new Tf(); t.Type = type; t.XSize = curX; t.YSize = ysize;
                    int fx;
                    switch (type)
                    {
                        case 0:
                        case 1:
                            t.Bits = br.Bits(3) + 2;
                            t.Data = DecodeImageStream(br, DivUp(curX, 1 << t.Bits), DivUp(ysize, 1 << t.Bits), false, out fx);
                            break;
                        case 3:
                            {
                                int n = br.Bits(8) + 1;
                                t.Bits = n > 16 ? 0 : n > 4 ? 1 : n > 2 ? 2 : 3;
                                int[] pal = DecodeImageStream(br, n, 1, false, out fx);
                                int[] table = new int[1 << (8 >> t.Bits)];
                                if (n > table.Length) throw new InvalidDataException();
                                table[0] = pal[0];
                                for (int i = 1; i < n; i++) table[i] = (int)AddPx((uint)pal[i], (uint)table[i - 1]);
                                t.Data = table; curX = DivUp(curX, 1 << t.Bits);
                                break;
                            }
                    }
                    tfs.Add(t);
                }
            }
            int cacheBits = 0;
            if (br.Bits(1) == 1) { cacheBits = br.Bits(4); if (cacheBits < 1 || cacheBits > 11) throw new InvalidDataException("Bad color cache."); }
            int metaBits = 0; int[] meta = null; int groups = 1;
            if (level0 && br.Bits(1) == 1)
            {
                metaBits = br.Bits(3) + 2; int mw = DivUp(curX, 1 << metaBits), mh = DivUp(ysize, 1 << metaBits); int fx;
                int[] mi = DecodeImageStream(br, mw, mh, false, out fx);
                meta = new int[mi.Length];
                for (int i = 0; i < mi.Length; i++) { meta[i] = (mi[i] >> 8) & 0xffff; if (meta[i] + 1 > groups) groups = meta[i] + 1; }
            }
            int[][][] codes = new int[groups][][];
            for (int g = 0; g < groups; g++)
            {
                codes[g] = new int[5][];
                for (int k = 0; k < 5; k++) codes[g][k] = ReadCode(br, AlphabetBase[k] + (k == 0 && cacheBits > 0 ? (1 << cacheBits) : 0));
            }
            int[] data = DecodePixels(br, curX, ysize, codes, meta, metaBits, cacheBits);
            finalX = curX;
            if (level0)
            {
                for (int i = tfs.Count - 1; i >= 0; i--) data = Inverse(tfs[i], data);
                finalX = xsize;
            }
            return data;
        }

        static int[] DecodePixels(WebpBitReader br, int w, int h, int[][][] codes, int[] meta, int metaBits, int cacheBits)
        {
            int[] data = new int[w * h]; int[] cache = cacheBits > 0 ? new int[1 << cacheBits] : null;
            int cacheShift = 32 - cacheBits; int total = w * h, pos = 0, x = 0, y = 0;
            int metaW = metaBits > 0 ? DivUp(w, 1 << metaBits) : 0; int metaMask = (1 << metaBits) - 1;
            int[][] grp = codes[0];
            if (meta != null) grp = codes[meta[0]];
            int cacheBase = 256 + 24;
            while (pos < total)
            {
                if (meta != null && (x & metaMask) == 0) grp = codes[meta[(y >> metaBits) * metaW + (x >> metaBits)]];
                int code = br.Symbol(grp[0]);
                if (code < 256)
                {
                    int r = br.Symbol(grp[1]), b = br.Symbol(grp[2]), a = br.Symbol(grp[3]);
                    int argb = (a << 24) | (r << 16) | (code << 8) | b;
                    data[pos++] = argb;
                    if (cache != null) cache[(int)(((uint)argb * 0x1e35a7bdu) >> cacheShift)] = argb;
                    if (++x >= w) { x = 0; y++; if (br.Eos) throw new InvalidDataException("Truncated VP8L."); }
                }
                else if (code < cacheBase)
                {
                    int len = CopyValue(br, code - 256);
                    int dsym = br.Symbol(grp[4]);
                    int dcode = CopyValue(br, dsym);
                    int dist;
                    if (dcode > 120) dist = dcode - 120;
                    else { int v = CodeToPlane[dcode - 1]; dist = (v >> 4) * w + (8 - (v & 15)); if (dist < 1) dist = 1; }
                    if (dist > pos || pos + len > total) throw new InvalidDataException("Bad backward reference.");
                    for (int i = 0; i < len; i++)
                    {
                        int argb = data[pos - dist]; data[pos] = argb; pos++;
                        if (cache != null) cache[(int)(((uint)argb * 0x1e35a7bdu) >> cacheShift)] = argb;
                    }
                    x += len; while (x >= w) { x -= w; y++; }
                    if (pos < total)
                    {
                        if (meta != null) grp = codes[meta[(y >> metaBits) * metaW + (x >> metaBits)]];
                    }
                    if (br.Eos) throw new InvalidDataException("Truncated VP8L.");
                }
                else
                {
                    if (cache == null) throw new InvalidDataException("Bad cache symbol.");
                    int argb = cache[code - cacheBase]; data[pos++] = argb;
                    if (++x >= w) { x = 0; y++; }
                }
            }
            return data;
        }

        static int CopyValue(WebpBitReader br, int sym)
        {
            if (sym < 4) return sym + 1;
            int extra = (sym - 2) >> 1; int offset = (2 + (sym & 1)) << extra;
            return offset + br.Bits(extra) + 1;
        }

        // ---- inverse transforms
        static uint AddPx(uint a, uint b)
        {
            return (((a & 0xff00ff00u) + (b & 0xff00ff00u)) & 0xff00ff00u) | (((a & 0x00ff00ffu) + (b & 0x00ff00ffu)) & 0x00ff00ffu);
        }
        static uint Avg2(uint a, uint b) { return (((a ^ b) & 0xfefefefeu) >> 1) + (a & b); }
        static int Clamp255(int v) { return v < 0 ? 0 : v > 255 ? 255 : v; }
        static int Abs(int v) { return v < 0 ? -v : v; }
        static uint Select(uint L, uint T, uint TL)
        {
            int pL = 0, pT = 0;
            for (int s = 0; s < 32; s += 8)
            {
                int l = (int)((L >> s) & 255), t = (int)((T >> s) & 255), tl = (int)((TL >> s) & 255);
                pL += Abs(t - tl); pT += Abs(l - tl);
            }
            return pL < pT ? L : T;
        }
        static uint ClampAddSubFull(uint a, uint b, uint c)
        {
            uint r = 0;
            for (int s = 0; s < 32; s += 8)
                r |= (uint)Clamp255((int)((a >> s) & 255) + (int)((b >> s) & 255) - (int)((c >> s) & 255)) << s;
            return r;
        }
        static uint ClampAddSubHalf(uint a, uint b)
        {
            uint r = 0;
            for (int s = 0; s < 32; s += 8)
            {
                int x = (int)((a >> s) & 255), y = (int)((b >> s) & 255);
                r |= (uint)Clamp255(x + (x - y) / 2) << s;
            }
            return r;
        }

        public static uint Predict(int mode, uint L, uint T, uint TR, uint TL)
        {
            switch (mode)
            {
                case 0: return 0xff000000u;
                case 1: return L;
                case 2: return T;
                case 3: return TR;
                case 4: return TL;
                case 5: return Avg2(Avg2(L, TR), T);
                case 6: return Avg2(L, TL);
                case 7: return Avg2(L, T);
                case 8: return Avg2(TL, T);
                case 9: return Avg2(T, TR);
                case 10: return Avg2(Avg2(L, TL), Avg2(T, TR));
                case 11: return Select(L, T, TL);
                case 12: return ClampAddSubFull(L, T, TL);
                case 13: return ClampAddSubHalf(Avg2(L, T), TL);
                default: return 0xff000000u;
            }
        }

        static int[] Inverse(Tf t, int[] data)
        {
            int w = t.XSize, h = t.YSize;
            switch (t.Type)
            {
                case 0:
                    {
                        int bw = DivUp(w, 1 << t.Bits);
                        data[0] = (int)AddPx((uint)data[0], 0xff000000u);
                        for (int x = 1; x < w; x++) data[x] = (int)AddPx((uint)data[x], (uint)data[x - 1]);
                        for (int y = 1; y < h; y++)
                        {
                            int row = y * w;
                            data[row] = (int)AddPx((uint)data[row], (uint)data[row - w]);
                            int by = (y >> t.Bits) * bw;
                            for (int x = 1; x < w; x++)
                            {
                                int mode = (t.Data[by + (x >> t.Bits)] >> 8) & 15;
                                int i = row + x;
                                uint pred = Predict(mode, (uint)data[i - 1], (uint)data[i - w], (uint)data[i - w + 1], (uint)data[i - w - 1]);
                                data[i] = (int)AddPx((uint)data[i], pred);
                            }
                        }
                        return data;
                    }
                case 1:
                    {
                        int bw = DivUp(w, 1 << t.Bits);
                        for (int y = 0; y < h; y++)
                        {
                            int by = (y >> t.Bits) * bw;
                            for (int x = 0; x < w; x++)
                            {
                                int tp = t.Data[by + (x >> t.Bits)];
                                int g2r = (sbyte)tp, g2b = (sbyte)(tp >> 8), r2b = (sbyte)(tp >> 16);
                                int i = y * w + x; uint px = (uint)data[i];
                                int green = (int)((px >> 8) & 255); int red = (int)((px >> 16) & 255); int blue = (int)(px & 255);
                                red = (red + ((g2r * (sbyte)green) >> 5)) & 255;
                                blue = (blue + ((g2b * (sbyte)green) >> 5)) & 255;
                                blue = (blue + ((r2b * (sbyte)red) >> 5)) & 255;
                                data[i] = (int)((px & 0xff00ff00u) | ((uint)red << 16) | (uint)blue);
                            }
                        }
                        return data;
                    }
                case 2:
                    for (int i = 0; i < data.Length; i++)
                    {
                        uint px = (uint)data[i]; uint g = (px >> 8) & 255;
                        uint rb = (((px & 0x00ff00ffu) + ((g << 16) | g)) & 0x00ff00ffu);
                        data[i] = (int)((px & 0xff00ff00u) | rb);
                    }
                    return data;
                default:
                    {
                        int[] outp = new int[w * h]; int bits = t.Bits; int[] table = t.Data;
                        int pw = DivUp(w, 1 << bits);
                        if (bits == 0) { for (int i = 0; i < outp.Length; i++) outp[i] = table[(data[i] >> 8) & 255]; return outp; }
                        int bpp = 8 >> bits, cnt = 1 << bits, msk = (1 << bpp) - 1;
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                            {
                                int g = (data[y * pw + (x >> bits)] >> 8) & 255;
                                outp[y * w + x] = table[(g >> ((x & (cnt - 1)) * bpp)) & msk];
                            }
                        return outp;
                    }
            }
        }
    }

    // ====================================================================== VP8 (lossy) decoder
    // Port of the VP8 key-frame decoding algorithm (RFC 6386). Probability / quantiser tables
    // are taken from libwebp (BSD-3-Clause, Copyright Google Inc.).
    internal static partial class WebpVp8
    {
        const int BPS = 32;
        const int YOFF = BPS * 1 + 8;
        const int UOFF = YOFF + BPS * 16 + BPS;
        const int VOFF = UOFF + 16;
        static readonly byte[] Bands = { 0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0 };
        static readonly int[] Zigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };
        static readonly byte[][] Cat = {
            new byte[] { 173, 148, 140 }, new byte[] { 176, 155, 140, 135 },
            new byte[] { 180, 157, 141, 134, 130 }, new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 } };

        sealed class BD
        {
            readonly byte[] d; int pos; readonly int end; uint value; int range = 255, bitCount;
            public BD(byte[] data, int start, int size)
            {
                d = data; pos = start; end = Math.Min(data.Length, start + size);
                value = (uint)((NB() << 8) | NB());
            }
            int NB() { return pos < end ? d[pos++] : 0; }
            public int Bit(int prob)
            {
                uint split = (uint)(1 + (((range - 1) * prob) >> 8)); uint S = split << 8; int r;
                if (value >= S) { r = 1; range -= (int)split; value -= S; } else { r = 0; range = (int)split; }
                while (range < 128) { value <<= 1; range <<= 1; if (++bitCount == 8) { bitCount = 0; value |= (uint)NB(); } }
                return r;
            }
            public int Bits(int n) { int v = 0; while (n-- > 0) v = (v << 1) | Bit(128); return v; }
            public int Signed(int n) { int v = Bits(n); return Bit(128) == 1 ? -v : v; }
        }

        static int Clip(int v, int max) { return v < 0 ? 0 : v > max ? max : v; }
        static byte C8(int v) { return (byte)(v < 0 ? 0 : v > 255 ? 255 : v); }

        public static int[] Decode(byte[] d, int off, int len, int alphOff, int alphLen, out int w, out int h)
        {
            if (len < 10) throw new InvalidDataException("Truncated VP8.");
            int bits = d[off] | (d[off + 1] << 8) | (d[off + 2] << 16);
            if ((bits & 1) != 0) throw new InvalidDataException("Not a VP8 key frame.");
            int partLen = bits >> 5;
            if (d[off + 3] != 0x9d || d[off + 4] != 0x01 || d[off + 5] != 0x2a) throw new InvalidDataException("Bad VP8 signature.");
            w = (d[off + 6] | (d[off + 7] << 8)) & 0x3fff; h = (d[off + 8] | (d[off + 9] << 8)) & 0x3fff;
            int p = off + 10, avail = len - 10;
            if (partLen > avail) throw new InvalidDataException("Bad VP8 partition.");
            int mbw = (w + 15) >> 4, mbh = (h + 15) >> 4;
            BD br = new BD(d, p, partLen);
            br.Bit(128); br.Bit(128); // colorspace, clamp
            // segment header
            bool useSeg = br.Bit(128) == 1, updMap = false, absDelta = false;
            int[] segQ = new int[4], segF = new int[4], segP = { 255, 255, 255 };
            if (useSeg)
            {
                updMap = br.Bit(128) == 1;
                if (br.Bit(128) == 1)
                {
                    absDelta = br.Bit(128) == 1;
                    for (int s = 0; s < 4; s++) segQ[s] = br.Bit(128) == 1 ? br.Signed(7) : 0;
                    for (int s = 0; s < 4; s++) segF[s] = br.Bit(128) == 1 ? br.Signed(6) : 0;
                }
                if (updMap) for (int s = 0; s < 3; s++) segP[s] = br.Bit(128) == 1 ? br.Bits(8) : 255;
            }
            // filter header
            bool simple = br.Bit(128) == 1; int level = br.Bits(6), sharp = br.Bits(3);
            bool useLfDelta = br.Bit(128) == 1; int[] refLf = new int[4], modeLf = new int[4];
            if (useLfDelta && br.Bit(128) == 1)
            {
                for (int i = 0; i < 4; i++) if (br.Bit(128) == 1) refLf[i] = br.Signed(6);
                for (int i = 0; i < 4; i++) if (br.Bit(128) == 1) modeLf[i] = br.Signed(6);
            }
            int filterType = level == 0 ? 0 : simple ? 1 : 2;
            // partitions
            int numParts = 1 << br.Bits(2);
            int pp = p + partLen, left = avail - partLen, last = numParts - 1;
            if (left < 3 * last) throw new InvalidDataException("Bad VP8 partitions.");
            int ps = pp + last * 3; left -= last * 3;
            BD[] parts = new BD[numParts];
            for (int i = 0; i < last; i++)
            {
                int sz = d[pp + i * 3] | (d[pp + i * 3 + 1] << 8) | (d[pp + i * 3 + 2] << 16);
                if (sz > left) sz = left;
                parts[i] = new BD(d, ps, sz); ps += sz; left -= sz;
            }
            parts[last] = new BD(d, ps, left);
            // quantisers
            int q0 = br.Bits(7);
            int dqy1dc = br.Bit(128) == 1 ? br.Signed(4) : 0, dqy2dc = br.Bit(128) == 1 ? br.Signed(4) : 0, dqy2ac = br.Bit(128) == 1 ? br.Signed(4) : 0;
            int dquvdc = br.Bit(128) == 1 ? br.Signed(4) : 0, dquvac = br.Bit(128) == 1 ? br.Signed(4) : 0;
            int[][] dq = new int[4][];
            for (int s = 0; s < 4; s++)
            {
                int q;
                if (useSeg) { q = segQ[s]; if (!absDelta) q += q0; } else q = q0;
                int[] m = new int[6];
                m[0] = WebpTables.DcTable[Clip(q + dqy1dc, 127)]; m[1] = WebpTables.AcTable[Clip(q, 127)];
                m[2] = WebpTables.DcTable[Clip(q + dqy2dc, 127)] * 2;
                m[3] = (WebpTables.AcTable[Clip(q + dqy2ac, 127)] * 101581) >> 16; if (m[3] < 8) m[3] = 8;
                m[4] = WebpTables.DcTable[Clip(q + dquvdc, 117)]; m[5] = WebpTables.AcTable[Clip(q + dquvac, 127)];
                dq[s] = m;
            }
            br.Bit(128); // update_proba
            byte[] P = new byte[1056];
            for (int i = 0; i < 1056; i++) P[i] = br.Bit(WebpTables.CoeffsUpdateProba[i]) == 1 ? (byte)br.Bits(8) : WebpTables.CoeffsProba0[i];
            bool useSkip = br.Bit(128) == 1; int skipP = useSkip ? br.Bits(8) : 0;

            // filter strengths
            int[] fLimit = new int[8], fIlevel = new int[8], fHev = new int[8];
            if (filterType > 0)
                for (int s = 0; s < 4; s++)
                {
                    int bl;
                    if (useSeg) { bl = segF[s]; if (!absDelta) bl += level; } else bl = level;
                    for (int i4 = 0; i4 <= 1; i4++)
                    {
                        int lv = bl;
                        if (useLfDelta) { lv += refLf[0]; if (i4 == 1) lv += modeLf[0]; }
                        lv = lv < 0 ? 0 : lv > 63 ? 63 : lv;
                        if (lv > 0)
                        {
                            int il = lv;
                            if (sharp > 0) { il >>= sharp > 4 ? 2 : 1; if (il > 9 - sharp) il = 9 - sharp; }
                            if (il < 1) il = 1;
                            fIlevel[s * 2 + i4] = il; fLimit[s * 2 + i4] = 2 * lv + il; fHev[s * 2 + i4] = lv >= 40 ? 2 : lv >= 15 ? 1 : 0;
                        }
                    }
                }

            int ys = mbw * 16, uvs = mbw * 8;
            byte[] Y = new byte[ys * mbh * 16], U = new byte[uvs * mbh * 8], V = new byte[uvs * mbh * 8];
            byte[] mbLimit = new byte[mbw * mbh], mbIl = new byte[mbw * mbh], mbHev = new byte[mbw * mbh], mbInner = new byte[mbw * mbh];
            int[] intraT = new int[4 * mbw], intraL = new int[4], topNz = new int[mbw], topNzDc = new int[mbw];
            int[] co = new int[384]; int[] dc = new int[16]; int[] tmp = new int[16];
            byte[] yuv = new byte[BPS * 17 + BPS * 9]; int[] imodes = new int[16]; bool[] blkNz = new bool[24];

            for (int mby = 0; mby < mbh; mby++)
            {
                BD tb = parts[mby & last];
                int leftNz = 0, leftNzDc = 0;
                for (int i = 0; i < 4; i++) intraL[i] = 0;
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    // ---- modes
                    int seg = 0;
                    if (updMap) seg = br.Bit(segP[0]) == 0 ? br.Bit(segP[1]) : br.Bit(segP[2]) + 2;
                    int skipFlag = useSkip ? br.Bit(skipP) : 0;
                    bool i4 = br.Bit(145) == 0; int ymode = 0, uvmode;
                    if (!i4)
                    {
                        ymode = br.Bit(156) == 1 ? (br.Bit(128) == 1 ? 1 : 3) : (br.Bit(163) == 1 ? 2 : 0);
                        for (int i = 0; i < 4; i++) { intraT[4 * mbx + i] = ymode; intraL[i] = ymode; }
                    }
                    else
                    {
                        for (int y = 0; y < 4; y++)
                        {
                            int lm = intraL[y];
                            for (int x = 0; x < 4; x++)
                            {
                                int pb = (intraT[4 * mbx + x] * 10 + lm) * 9; byte[] bp = WebpTables.BModesProba;
                                int m = br.Bit(bp[pb]) == 0 ? 0 :
                                    br.Bit(bp[pb + 1]) == 0 ? 1 :
                                    br.Bit(bp[pb + 2]) == 0 ? 2 :
                                    br.Bit(bp[pb + 3]) == 0 ? (br.Bit(bp[pb + 4]) == 0 ? 3 : (br.Bit(bp[pb + 5]) == 0 ? 4 : 5)) :
                                    (br.Bit(bp[pb + 6]) == 0 ? 6 : (br.Bit(bp[pb + 7]) == 0 ? 7 : (br.Bit(bp[pb + 8]) == 0 ? 8 : 9)));
                                intraT[4 * mbx + x] = m; imodes[y * 4 + x] = m; lm = m;
                            }
                            intraL[y] = lm;
                        }
                    }
                    uvmode = br.Bit(142) == 0 ? 0 : br.Bit(114) == 0 ? 2 : (br.Bit(183) == 1 ? 1 : 3);

                    // ---- residuals
                    int[] q = dq[seg];
                    bool skip = skipFlag == 1;
                    Array.Clear(blkNz, 0, 24);
                    if (!skip)
                    {
                        Array.Clear(co, 0, 384);
                        bool any = false; int first, acType;
                        if (!i4)
                        {
                            Array.Clear(dc, 0, 16);
                            int nz = Coeffs(tb, P, 1, topNzDc[mbx] + leftNzDc, q[2], q[3], 0, dc, 0);
                            topNzDc[mbx] = leftNzDc = nz > 0 ? 1 : 0;
                            Wht(dc, co, tmp); first = 1; acType = 0;
                        }
                        else { first = 0; acType = 3; }
                        int tnz = topNz[mbx] & 0x0f, lnz = leftNz & 0x0f, blk = 0;
                        for (int y = 0; y < 4; y++)
                        {
                            int l = lnz & 1;
                            for (int x = 0; x < 4; x++)
                            {
                                int ctx = l + (tnz & 1);
                                int nz = Coeffs(tb, P, acType, ctx, q[0], q[1], first, co, blk * 16);
                                l = nz > first ? 1 : 0;
                                tnz = (tnz >> 1) | (l << 7);
                                int code = nz > 3 ? 3 : nz > 1 ? 2 : (co[blk * 16] != 0 ? 1 : 0);
                                if (code != 0) { blkNz[blk] = true; any = true; }
                                blk++;
                            }
                            tnz >>= 4; lnz = (lnz >> 1) | (l << 7);
                        }
                        int outT = tnz, outL = lnz >> 4;
                        for (int ch = 0; ch < 4; ch += 2)
                        {
                            tnz = topNz[mbx] >> (4 + ch); lnz = leftNz >> (4 + ch);
                            for (int y = 0; y < 2; y++)
                            {
                                int l = lnz & 1;
                                for (int x = 0; x < 2; x++)
                                {
                                    int ctx = l + (tnz & 1);
                                    int nz = Coeffs(tb, P, 2, ctx, q[4], q[5], 0, co, blk * 16);
                                    l = nz > 0 ? 1 : 0;
                                    tnz = (tnz >> 1) | (l << 3);
                                    int code = nz > 3 ? 3 : nz > 1 ? 2 : (co[blk * 16] != 0 ? 1 : 0);
                                    if (code != 0) { blkNz[blk] = true; any = true; }
                                    blk++;
                                }
                                tnz >>= 2; lnz = (lnz >> 1) | (l << 5);
                            }
                            outT |= (tnz << 4) << ch; outL |= (lnz & 0xf0) << ch;
                        }
                        topNz[mbx] = outT; leftNz = outL;
                        skip = !any;
                    }
                    else
                    {
                        leftNz = topNz[mbx] = 0;
                        if (!i4) { leftNzDc = topNzDc[mbx] = 0; }
                    }
                    int mi = mby * mbw + mbx;
                    if (filterType > 0)
                    {
                        int fi = seg * 2 + (i4 ? 1 : 0);
                        mbLimit[mi] = (byte)fLimit[fi]; mbIl[mi] = (byte)fIlevel[fi]; mbHev[mi] = (byte)fHev[fi];
                        mbInner[mi] = (byte)((i4 || !skip) ? 1 : 0);
                    }

                    // ---- reconstruction
                    int x0 = mbx * 16, y0 = mby * 16;
                    for (int j = 0; j < 16; j++) yuv[YOFF + j * BPS - 1] = mbx > 0 ? Y[(y0 + j) * ys + x0 - 1] : (byte)129;
                    for (int j = 0; j < 8; j++)
                    {
                        yuv[UOFF + j * BPS - 1] = mbx > 0 ? U[(mby * 8 + j) * uvs + mbx * 8 - 1] : (byte)129;
                        yuv[VOFF + j * BPS - 1] = mbx > 0 ? V[(mby * 8 + j) * uvs + mbx * 8 - 1] : (byte)129;
                    }
                    if (mby > 0)
                    {
                        byte tl = mbx > 0 ? Y[(y0 - 1) * ys + x0 - 1] : (byte)129;
                        yuv[YOFF - BPS - 1] = tl;
                        yuv[UOFF - BPS - 1] = mbx > 0 ? U[(mby * 8 - 1) * uvs + mbx * 8 - 1] : (byte)129;
                        yuv[VOFF - BPS - 1] = mbx > 0 ? V[(mby * 8 - 1) * uvs + mbx * 8 - 1] : (byte)129;
                        Buffer.BlockCopy(Y, (y0 - 1) * ys + x0, yuv, YOFF - BPS, 16);
                        Buffer.BlockCopy(U, (mby * 8 - 1) * uvs + mbx * 8, yuv, UOFF - BPS, 8);
                        Buffer.BlockCopy(V, (mby * 8 - 1) * uvs + mbx * 8, yuv, VOFF - BPS, 8);
                        if (mbx < mbw - 1) Buffer.BlockCopy(Y, (y0 - 1) * ys + x0 + 16, yuv, YOFF - BPS + 16, 4);
                        else { byte v = Y[(y0 - 1) * ys + x0 + 15]; for (int i = 0; i < 4; i++) yuv[YOFF - BPS + 16 + i] = v; }
                    }
                    else
                    {
                        for (int i = -1; i < 21; i++) yuv[YOFF - BPS + i] = 127;
                        for (int i = -1; i < 9; i++) { yuv[UOFF - BPS + i] = 127; yuv[VOFF - BPS + i] = 127; }
                    }
                    for (int k = 1; k <= 3; k++) for (int i = 0; i < 4; i++) yuv[YOFF - BPS + 16 + i + 4 * k * BPS] = yuv[YOFF - BPS + 16 + i];

                    if (!i4)
                    {
                        Pred16(yuv, YOFF, ymode, mbx, mby);
                        for (int b = 0; b < 16; b++) if (blkNz[b]) Idct(co, b * 16, yuv, YOFF + (b >> 2) * 4 * BPS + (b & 3) * 4, tmp);
                    }
                    else
                        for (int b = 0; b < 16; b++)
                        {
                            int dst = YOFF + (b >> 2) * 4 * BPS + (b & 3) * 4;
                            Pred4(yuv, dst, imodes[b]);
                            if (blkNz[b]) Idct(co, b * 16, yuv, dst, tmp);
                        }
                    Pred8(yuv, UOFF, uvmode, mbx, mby); Pred8(yuv, VOFF, uvmode, mbx, mby);
                    for (int b = 0; b < 4; b++)
                    {
                        int o = (b >> 1) * 4 * BPS + (b & 1) * 4;
                        if (blkNz[16 + b]) Idct(co, (16 + b) * 16, yuv, UOFF + o, tmp);
                        if (blkNz[20 + b]) Idct(co, (20 + b) * 16, yuv, VOFF + o, tmp);
                    }
                    for (int j = 0; j < 16; j++) Buffer.BlockCopy(yuv, YOFF + j * BPS, Y, (y0 + j) * ys + x0, 16);
                    for (int j = 0; j < 8; j++)
                    {
                        Buffer.BlockCopy(yuv, UOFF + j * BPS, U, (mby * 8 + j) * uvs + mbx * 8, 8);
                        Buffer.BlockCopy(yuv, VOFF + j * BPS, V, (mby * 8 + j) * uvs + mbx * 8, 8);
                    }
                }
            }

            if (filterType > 0)
                for (int mby = 0; mby < mbh; mby++)
                    for (int mbx = 0; mbx < mbw; mbx++)
                    {
                        int mi = mby * mbw + mbx; int limit = mbLimit[mi]; if (limit == 0) continue;
                        int il = mbIl[mi], hev = mbHev[mi]; bool inner = mbInner[mi] != 0;
                        int yd = mby * 16 * ys + mbx * 16, ud = mby * 8 * uvs + mbx * 8;
                        if (filterType == 1)
                        {
                            if (mbx > 0) SimpleLoop(Y, yd, 1, ys, 16, limit + 4);
                            if (inner) for (int k = 1; k <= 3; k++) SimpleLoop(Y, yd + 4 * k, 1, ys, 16, limit);
                            if (mby > 0) SimpleLoop(Y, yd, ys, 1, 16, limit + 4);
                            if (inner) for (int k = 1; k <= 3; k++) SimpleLoop(Y, yd + 4 * k * ys, ys, 1, 16, limit);
                        }
                        else
                        {
                            if (mbx > 0) { Loop26(Y, yd, 1, ys, 16, limit + 4, il, hev); Loop26(U, ud, 1, uvs, 8, limit + 4, il, hev); Loop26(V, ud, 1, uvs, 8, limit + 4, il, hev); }
                            if (inner)
                            {
                                for (int k = 1; k <= 3; k++) Loop24(Y, yd + 4 * k, 1, ys, 16, limit, il, hev);
                                Loop24(U, ud + 4, 1, uvs, 8, limit, il, hev); Loop24(V, ud + 4, 1, uvs, 8, limit, il, hev);
                            }
                            if (mby > 0) { Loop26(Y, yd, ys, 1, 16, limit + 4, il, hev); Loop26(U, ud, uvs, 1, 8, limit + 4, il, hev); Loop26(V, ud, uvs, 1, 8, limit + 4, il, hev); }
                            if (inner)
                            {
                                for (int k = 1; k <= 3; k++) Loop24(Y, yd + 4 * k * ys, ys, 1, 16, limit, il, hev);
                                Loop24(U, ud + 4 * uvs, uvs, 1, 8, limit, il, hev); Loop24(V, ud + 4 * uvs, uvs, 1, 8, limit, il, hev);
                            }
                        }
                    }

            byte[] alpha = null;
            if (alphLen > 1)
            {
                int hdr = d[alphOff]; int comp = hdr & 3, filt = (hdr >> 2) & 3;
                if (comp == 0) { alpha = new byte[w * h]; Buffer.BlockCopy(d, alphOff + 1, alpha, 0, Math.Min(alpha.Length, alphLen - 1)); }
                else alpha = WebpVp8l.DecodeAlpha(d, alphOff + 1, alphLen - 1, w, h);
                if (filt != 0) Unfilter(alpha, w, h, filt);
            }
            return ToArgb(Y, U, V, ys, uvs, w, h, alpha);
        }

        static void Unfilter(byte[] a, int w, int h, int f)
        {
            for (int y = 0; y < h; y++)
            {
                int r = y * w;
                if (y == 0 || f == 1) { if (y > 0) a[r] += a[r - w]; for (int x = 1; x < w; x++) a[r + x] += a[r + x - 1]; continue; }
                if (f == 2) { for (int x = 0; x < w; x++) a[r + x] += a[r - w + x]; continue; }
                a[r] += a[r - w];
                for (int x = 1; x < w; x++) { int g = a[r + x - 1] + a[r - w + x] - a[r - w + x - 1]; a[r + x] += (byte)(g < 0 ? 0 : g > 255 ? 255 : g); }
            }
        }

        // ---- coefficient parsing
        static int Coeffs(BD br, byte[] P, int t, int ctx, int dqDc, int dqAc, int n, int[] o, int off)
        {
            int pi = ((t * 8 + Bands[n]) * 3 + ctx) * 11;
            for (; n < 16; ++n)
            {
                if (br.Bit(P[pi]) == 0) return n;
                while (br.Bit(P[pi + 1]) == 0)
                {
                    ++n; pi = ((t * 8 + Bands[n]) * 3) * 11;
                    if (n == 16) return 16;
                }
                int pn = (t * 8 + Bands[n + 1]) * 33; int v;
                if (br.Bit(P[pi + 2]) == 0) { v = 1; pi = pn + 11; }
                else { v = Large(br, P, pi); pi = pn + 22; }
                int sg = br.Bit(128);
                o[off + Zigzag[n]] = (sg == 1 ? -v : v) * (n > 0 ? dqAc : dqDc);
            }
            return 16;
        }

        static int Large(BD br, byte[] P, int pi)
        {
            int v;
            if (br.Bit(P[pi + 3]) == 0)
            {
                if (br.Bit(P[pi + 4]) == 0) v = 2; else v = 3 + br.Bit(P[pi + 5]);
            }
            else if (br.Bit(P[pi + 6]) == 0)
            {
                if (br.Bit(P[pi + 7]) == 0) v = 5 + br.Bit(159);
                else { v = 7 + 2 * br.Bit(165); v += br.Bit(145); }
            }
            else
            {
                int bit1 = br.Bit(P[pi + 8]); int bit0 = br.Bit(P[pi + 9 + bit1]); int cat = 2 * bit1 + bit0;
                v = 0; byte[] tab = Cat[cat];
                for (int i = 0; i < tab.Length; i++) v += v + br.Bit(tab[i]);
                v += 3 + (8 << cat);
            }
            return v;
        }

        static void Wht(int[] inp, int[] o, int[] tmp)
        {
            for (int i = 0; i < 4; i++)
            {
                int a0 = inp[i] + inp[12 + i], a1 = inp[4 + i] + inp[8 + i], a2 = inp[4 + i] - inp[8 + i], a3 = inp[i] - inp[12 + i];
                tmp[i] = a0 + a1; tmp[8 + i] = a0 - a1; tmp[4 + i] = a3 + a2; tmp[12 + i] = a3 - a2;
            }
            int op = 0;
            for (int i = 0; i < 4; i++)
            {
                int dc = tmp[i * 4] + 3, a0 = dc + tmp[3 + i * 4], a1 = tmp[1 + i * 4] + tmp[2 + i * 4], a2 = tmp[1 + i * 4] - tmp[2 + i * 4], a3 = dc - tmp[3 + i * 4];
                o[op] = (a0 + a1) >> 3; o[op + 16] = (a3 + a2) >> 3; o[op + 32] = (a0 - a1) >> 3; o[op + 48] = (a3 - a2) >> 3;
                op += 64;
            }
        }

        static int Mul1(int a) { return ((a * 20091) >> 16) + a; }
        static int Mul2(int a) { return (a * 35468) >> 16; }

        static void Idct(int[] c, int co, byte[] dst, int d, int[] tmp)
        {
            int t = 0;
            for (int i = 0; i < 4; i++)
            {
                int a = c[co + i] + c[co + 8 + i], b = c[co + i] - c[co + 8 + i];
                int cc = Mul2(c[co + 4 + i]) - Mul1(c[co + 12 + i]), dd = Mul1(c[co + 4 + i]) + Mul2(c[co + 12 + i]);
                tmp[t] = a + dd; tmp[t + 1] = b + cc; tmp[t + 2] = b - cc; tmp[t + 3] = a - dd; t += 4;
            }
            for (int i = 0; i < 4; i++)
            {
                int dc = tmp[i] + 4, a = dc + tmp[8 + i], b = dc - tmp[8 + i];
                int cc = Mul2(tmp[4 + i]) - Mul1(tmp[12 + i]), dd = Mul1(tmp[4 + i]) + Mul2(tmp[12 + i]);
                dst[d] = C8(dst[d] + ((a + dd) >> 3)); dst[d + 1] = C8(dst[d + 1] + ((b + cc) >> 3));
                dst[d + 2] = C8(dst[d + 2] + ((b - cc) >> 3)); dst[d + 3] = C8(dst[d + 3] + ((a - dd) >> 3));
                d += BPS;
            }
        }

        // ---- intra prediction
        static void TM(byte[] b, int d, int size)
        {
            int tp = d - BPS;
            for (int y = 0; y < size; y++)
            {
                int l = b[d - 1] - b[tp - 1];
                for (int x = 0; x < size; x++) b[d + x] = C8(b[tp + x] + l);
                d += BPS;
            }
        }
        static void Fill(byte[] b, int d, int size, int v) { for (int j = 0; j < size; j++) for (int i = 0; i < size; i++) b[d + j * BPS + i] = (byte)v; }

        static void Pred16(byte[] b, int d, int mode, int mbx, int mby)
        {
            switch (mode)
            {
                case 0:
                    {
                        int dc = 0;
                        if (mbx > 0 && mby > 0) { dc = 16; for (int j = 0; j < 16; j++) dc += b[d - 1 + j * BPS] + b[d + j - BPS]; Fill(b, d, 16, dc >> 5); }
                        else if (mby > 0) { dc = 8; for (int i = 0; i < 16; i++) dc += b[d + i - BPS]; Fill(b, d, 16, dc >> 4); }
                        else if (mbx > 0) { dc = 8; for (int j = 0; j < 16; j++) dc += b[d - 1 + j * BPS]; Fill(b, d, 16, dc >> 4); }
                        else Fill(b, d, 16, 0x80);
                        break;
                    }
                case 1: TM(b, d, 16); break;
                case 2: for (int j = 0; j < 16; j++) Buffer.BlockCopy(b, d - BPS, b, d + j * BPS, 16); break;
                default: for (int j = 0; j < 16; j++) { byte v = b[d + j * BPS - 1]; for (int i = 0; i < 16; i++) b[d + j * BPS + i] = v; } break;
            }
        }

        static void Pred8(byte[] b, int d, int mode, int mbx, int mby)
        {
            switch (mode)
            {
                case 0:
                    {
                        int dc;
                        if (mbx > 0 && mby > 0) { dc = 8; for (int i = 0; i < 8; i++) dc += b[d + i - BPS] + b[d - 1 + i * BPS]; Fill(b, d, 8, dc >> 4); }
                        else if (mby > 0) { dc = 4; for (int i = 0; i < 8; i++) dc += b[d + i - BPS]; Fill(b, d, 8, dc >> 3); }
                        else if (mbx > 0) { dc = 4; for (int i = 0; i < 8; i++) dc += b[d - 1 + i * BPS]; Fill(b, d, 8, dc >> 3); }
                        else Fill(b, d, 8, 0x80);
                        break;
                    }
                case 1: TM(b, d, 8); break;
                case 2: for (int j = 0; j < 8; j++) Buffer.BlockCopy(b, d - BPS, b, d + j * BPS, 8); break;
                default: for (int j = 0; j < 8; j++) { byte v = b[d + j * BPS - 1]; for (int i = 0; i < 8; i++) b[d + j * BPS + i] = v; } break;
            }
        }

        static int A3(int a, int b, int c) { return (a + 2 * b + c + 2) >> 2; }
        static int A2(int a, int b) { return (a + b + 1) >> 1; }

        static void Pred4(byte[] b, int d, int mode)
        {
            int T = d - BPS;
            int X = b[T - 1], A = b[T], B = b[T + 1], C = b[T + 2], D = b[T + 3], E = b[T + 4], F = b[T + 5], G = b[T + 6], H = b[T + 7];
            int I = b[d - 1], J = b[d - 1 + BPS], K = b[d - 1 + 2 * BPS], L = b[d - 1 + 3 * BPS];
            switch (mode)
            {
                case 0: { int dc = 4; for (int i = 0; i < 4; i++) dc += b[T + i] + b[d - 1 + i * BPS]; Fill(b, d, 4, dc >> 3); break; }
                case 1: TM(b, d, 4); break;
                case 2:
                    {
                        int v0 = A3(X, A, B), v1 = A3(A, B, C), v2 = A3(B, C, D), v3 = A3(C, D, E);
                        for (int j = 0; j < 4; j++) { b[d + j * BPS] = (byte)v0; b[d + j * BPS + 1] = (byte)v1; b[d + j * BPS + 2] = (byte)v2; b[d + j * BPS + 3] = (byte)v3; }
                        break;
                    }
                case 3:
                    {
                        int[] v = { A3(X, I, J), A3(I, J, K), A3(J, K, L), A3(K, L, L) };
                        for (int j = 0; j < 4; j++) for (int i = 0; i < 4; i++) b[d + j * BPS + i] = (byte)v[j];
                        break;
                    }
                case 4: // RD
                    P(b, d, 0, 3, A3(J, K, L)); P(b, d, 1, 3, A3(I, J, K)); P(b, d, 0, 2, A3(I, J, K));
                    P(b, d, 2, 3, A3(X, I, J)); P(b, d, 1, 2, A3(X, I, J)); P(b, d, 0, 1, A3(X, I, J));
                    P(b, d, 3, 3, A3(A, X, I)); P(b, d, 2, 2, A3(A, X, I)); P(b, d, 1, 1, A3(A, X, I)); P(b, d, 0, 0, A3(A, X, I));
                    P(b, d, 3, 2, A3(B, A, X)); P(b, d, 2, 1, A3(B, A, X)); P(b, d, 1, 0, A3(B, A, X));
                    P(b, d, 3, 1, A3(C, B, A)); P(b, d, 2, 0, A3(C, B, A)); P(b, d, 3, 0, A3(D, C, B));
                    break;
                case 5: // VR
                    P(b, d, 0, 0, A2(X, A)); P(b, d, 1, 2, A2(X, A)); P(b, d, 1, 0, A2(A, B)); P(b, d, 2, 2, A2(A, B));
                    P(b, d, 2, 0, A2(B, C)); P(b, d, 3, 2, A2(B, C)); P(b, d, 3, 0, A2(C, D));
                    P(b, d, 0, 3, A3(K, J, I)); P(b, d, 0, 2, A3(J, I, X)); P(b, d, 0, 1, A3(I, X, A)); P(b, d, 1, 3, A3(I, X, A));
                    P(b, d, 1, 1, A3(X, A, B)); P(b, d, 2, 3, A3(X, A, B)); P(b, d, 2, 1, A3(A, B, C)); P(b, d, 3, 3, A3(A, B, C));
                    P(b, d, 3, 1, A3(B, C, D));
                    break;
                case 6: // LD
                    P(b, d, 0, 0, A3(A, B, C)); P(b, d, 1, 0, A3(B, C, D)); P(b, d, 0, 1, A3(B, C, D));
                    P(b, d, 2, 0, A3(C, D, E)); P(b, d, 1, 1, A3(C, D, E)); P(b, d, 0, 2, A3(C, D, E));
                    P(b, d, 3, 0, A3(D, E, F)); P(b, d, 2, 1, A3(D, E, F)); P(b, d, 1, 2, A3(D, E, F)); P(b, d, 0, 3, A3(D, E, F));
                    P(b, d, 3, 1, A3(E, F, G)); P(b, d, 2, 2, A3(E, F, G)); P(b, d, 1, 3, A3(E, F, G));
                    P(b, d, 3, 2, A3(F, G, H)); P(b, d, 2, 3, A3(F, G, H)); P(b, d, 3, 3, A3(G, H, H));
                    break;
                case 7: // VL
                    P(b, d, 0, 0, A2(A, B)); P(b, d, 1, 0, A2(B, C)); P(b, d, 0, 2, A2(B, C));
                    P(b, d, 2, 0, A2(C, D)); P(b, d, 1, 2, A2(C, D)); P(b, d, 3, 0, A2(D, E)); P(b, d, 2, 2, A2(D, E));
                    P(b, d, 0, 1, A3(A, B, C)); P(b, d, 1, 1, A3(B, C, D)); P(b, d, 0, 3, A3(B, C, D));
                    P(b, d, 2, 1, A3(C, D, E)); P(b, d, 1, 3, A3(C, D, E)); P(b, d, 3, 1, A3(D, E, F)); P(b, d, 2, 3, A3(D, E, F));
                    P(b, d, 3, 2, A3(E, F, G)); P(b, d, 3, 3, A3(F, G, H));
                    break;
                case 8: // HD
                    P(b, d, 0, 0, A2(I, X)); P(b, d, 2, 1, A2(I, X)); P(b, d, 0, 1, A2(J, I)); P(b, d, 2, 2, A2(J, I));
                    P(b, d, 0, 2, A2(K, J)); P(b, d, 2, 3, A2(K, J)); P(b, d, 0, 3, A2(L, K));
                    P(b, d, 3, 0, A3(A, B, C)); P(b, d, 2, 0, A3(X, A, B)); P(b, d, 1, 0, A3(I, X, A)); P(b, d, 3, 1, A3(I, X, A));
                    P(b, d, 1, 1, A3(J, I, X)); P(b, d, 3, 2, A3(J, I, X)); P(b, d, 1, 2, A3(K, J, I)); P(b, d, 3, 3, A3(K, J, I));
                    P(b, d, 1, 3, A3(L, K, J));
                    break;
                default: // HU
                    P(b, d, 0, 0, A2(I, J)); P(b, d, 2, 0, A2(J, K)); P(b, d, 0, 1, A2(J, K)); P(b, d, 2, 1, A2(K, L)); P(b, d, 0, 2, A2(K, L));
                    P(b, d, 1, 0, A3(I, J, K)); P(b, d, 3, 0, A3(J, K, L)); P(b, d, 1, 1, A3(J, K, L));
                    P(b, d, 3, 1, A3(K, L, L)); P(b, d, 1, 2, A3(K, L, L));
                    P(b, d, 3, 2, L); P(b, d, 2, 2, L); P(b, d, 0, 3, L); P(b, d, 1, 3, L); P(b, d, 2, 3, L); P(b, d, 3, 3, L);
                    break;
            }
        }
        static void P(byte[] b, int d, int x, int y, int v) { b[d + x + y * BPS] = (byte)v; }

        // ---- loop filter
        static int SC1(int v) { return v < -128 ? -128 : v > 127 ? 127 : v; }
        static int SC2(int v) { return v < -16 ? -16 : v > 15 ? 15 : v; }
        static int Ab(int v) { return v < 0 ? -v : v; }

        static void F2(byte[] p, int i, int s)
        {
            int p1 = p[i - 2 * s], p0 = p[i - s], q0 = p[i], q1 = p[i + s];
            int a = 3 * (q0 - p0) + SC1(p1 - q1); int a1 = SC2((a + 4) >> 3), a2 = SC2((a + 3) >> 3);
            p[i - s] = C8(p0 + a2); p[i] = C8(q0 - a1);
        }
        static void F4(byte[] p, int i, int s)
        {
            int p1 = p[i - 2 * s], p0 = p[i - s], q0 = p[i], q1 = p[i + s];
            int a = 3 * (q0 - p0); int a1 = SC2((a + 4) >> 3), a2 = SC2((a + 3) >> 3), a3 = (a1 + 1) >> 1;
            p[i - 2 * s] = C8(p1 + a3); p[i - s] = C8(p0 + a2); p[i] = C8(q0 - a1); p[i + s] = C8(q1 - a3);
        }
        static void F6(byte[] p, int i, int s)
        {
            int p2 = p[i - 3 * s], p1 = p[i - 2 * s], p0 = p[i - s], q0 = p[i], q1 = p[i + s], q2 = p[i + 2 * s];
            int a = SC1(3 * (q0 - p0) + SC1(p1 - q1));
            int a1 = (27 * a + 63) >> 7, a2 = (18 * a + 63) >> 7, a3 = (9 * a + 63) >> 7;
            p[i - 3 * s] = C8(p2 + a3); p[i - 2 * s] = C8(p1 + a2); p[i - s] = C8(p0 + a1);
            p[i] = C8(q0 - a1); p[i + s] = C8(q1 - a2); p[i + 2 * s] = C8(q2 - a3);
        }
        static bool Hev(byte[] p, int i, int s, int th) { return Ab(p[i - 2 * s] - p[i - s]) > th || Ab(p[i + s] - p[i]) > th; }
        static bool Needs2(byte[] p, int i, int s, int t, int it)
        {
            int p3 = p[i - 4 * s], p2 = p[i - 3 * s], p1 = p[i - 2 * s], p0 = p[i - s], q0 = p[i], q1 = p[i + s], q2 = p[i + 2 * s], q3 = p[i + 3 * s];
            if (4 * Ab(p0 - q0) + Ab(p1 - q1) > t) return false;
            return Ab(p3 - p2) <= it && Ab(p2 - p1) <= it && Ab(p1 - p0) <= it && Ab(q3 - q2) <= it && Ab(q2 - q1) <= it && Ab(q1 - q0) <= it;
        }
        static void SimpleLoop(byte[] p, int i, int hs, int vs, int size, int thresh)
        {
            int t2 = 2 * thresh + 1;
            for (int k = 0; k < size; k++, i += vs)
                if (4 * Ab(p[i - hs] - p[i]) + Ab(p[i - 2 * hs] - p[i + hs]) <= t2) F2(p, i, hs);
        }
        static void Loop26(byte[] p, int i, int hs, int vs, int size, int thresh, int ith, int hevT)
        {
            int t2 = 2 * thresh + 1;
            for (int k = 0; k < size; k++, i += vs)
                if (Needs2(p, i, hs, t2, ith)) { if (Hev(p, i, hs, hevT)) F2(p, i, hs); else F6(p, i, hs); }
        }
        static void Loop24(byte[] p, int i, int hs, int vs, int size, int thresh, int ith, int hevT)
        {
            int t2 = 2 * thresh + 1;
            for (int k = 0; k < size; k++, i += vs)
                if (Needs2(p, i, hs, t2, ith)) { if (Hev(p, i, hs, hevT)) F2(p, i, hs); else F4(p, i, hs); }
        }

        // ---- YUV -> ARGB with libwebp's "fancy" chroma upsampling
        static int Mh(int v, int c) { return (v * c) >> 8; }
        static int Cl(int v) { return (v & ~16383) == 0 ? v >> 6 : (v < 0 ? 0 : 255); }
        static int Rgb(int y, int u, int v)
        {
            int yy = Mh(y, 19077);
            return (Cl(yy + Mh(v, 26149) - 14234) << 16) | (Cl(yy - Mh(u, 6419) - Mh(v, 13320) + 8708) << 8) | Cl(yy + Mh(u, 33050) - 17685);
        }

        static int[] ToArgb(byte[] Y, byte[] U, byte[] V, int ys, int uvs, int w, int h, byte[] alpha)
        {
            int[] outp = new int[w * h];
            int[] tu = new int[w + 1], tv = new int[w + 1], bu = new int[w + 1], bv = new int[w + 1];
            // row 0
            Up(U, V, 0, 0, w, tu, tv, bu, bv, false);
            for (int x = 0; x < w; x++) outp[x] = Rgb(Y[x], tu[x], tv[x]);
            int uvRows = (h + 1) >> 1;
            for (int k = 1; 2 * k - 1 < h; k++)
            {
                int topRow = 2 * k - 1, botRow = 2 * k;
                int topU = (k - 1) * uvs, curU = (k < uvRows ? k : k - 1) * uvs;
                bool hasBot = botRow < h;
                Up(U, V, topU, curU, w, tu, tv, bu, bv, true);
                for (int x = 0; x < w; x++) outp[topRow * w + x] = Rgb(Y[topRow * ys + x], tu[x], tv[x]);
                if (hasBot) for (int x = 0; x < w; x++) outp[botRow * w + x] = Rgb(Y[botRow * ys + x], bu[x], bv[x]);
            }
            if (alpha != null) for (int i = 0; i < outp.Length; i++) outp[i] |= alpha[i] << 24;
            else for (int i = 0; i < outp.Length; i++) outp[i] |= unchecked((int)0xff000000);
            return outp;
        }

        // Computes upsampled chroma for the top row (tu,tv) and bottom row (bu,bv) of a pair.
        static void Up(byte[] U, byte[] V, int topO, int curO, int len, int[] tu, int[] tv, int[] bu, int[] bv, bool both)
        {
            UpCh(U, topO, curO, len, tu, bu);
            UpCh(V, topO, curO, len, tv, bv);
        }

        static void UpCh(byte[] S, int topO, int curO, int len, int[] top, int[] bot)
        {
            int lastPair = (len - 1) >> 1;
            int tl = S[topO], l = S[curO];
            top[0] = (3 * tl + l + 2) >> 2; bot[0] = (3 * l + tl + 2) >> 2;
            for (int x = 1; x <= lastPair; x++)
            {
                int t = S[topO + x], uv = S[curO + x];
                int avg = tl + t + l + uv + 8;
                int d12 = (avg + 2 * (t + l)) >> 3, d03 = (avg + 2 * (tl + uv)) >> 3;
                top[2 * x - 1] = (d12 + tl) >> 1; top[2 * x] = (d03 + t) >> 1;
                bot[2 * x - 1] = (d03 + l) >> 1; bot[2 * x] = (d12 + uv) >> 1;
                tl = t; l = uv;
            }
            if ((len & 1) == 0) { top[len - 1] = (3 * tl + l + 2) >> 2; bot[len - 1] = (3 * l + tl + 2) >> 2; }
        }
    }

    // ====================================================================== VP8 (lossy) encoder
    // Key frames only. Full 16x16, 4x4 and chroma intra mode search with rate/distortion
    // decisions and per-image adapted coefficient probabilities.
    internal static partial class WebpVp8
    {
        sealed class BoolWriter
        {
            byte[] buf = new byte[1 << 16]; int len; uint bottom; int range = 255, bitCount = 24;
            public int Length { get { return len; } }
            void Out(byte b) { if (len == buf.Length) Array.Resize(ref buf, len * 2); buf[len++] = b; }
            void Carry() { int i = len - 1; while (i >= 0 && buf[i] == 255) buf[i--] = 0; if (i >= 0) buf[i]++; }
            public void Put(int bit, int prob)
            {
                int split = 1 + (((range - 1) * prob) >> 8);
                if (bit != 0) { bottom += (uint)split; range -= split; } else range = split;
                while (range < 128)
                {
                    range <<= 1;
                    if ((bottom & 0x80000000u) != 0) Carry();
                    bottom <<= 1;
                    if (--bitCount == 0) { Out((byte)(bottom >> 24)); bottom &= 0xffffffu; bitCount = 8; }
                }
            }
            public void Bits(int v, int n) { while (n-- > 0) Put((v >> n) & 1, 128); }
            public byte[] Finish() { for (int i = 0; i < 32; i++) Put(0, 128); byte[] r = new byte[len]; Buffer.BlockCopy(buf, 0, r, 0, len); return r; }
        }

        /// <summary>Receives coefficient tokens: estimates their cost, counts them or writes them.</summary>
        sealed class Sink
        {
            public byte[] P; public int[] Count; public BoolWriter Out; public double Cost;
            public void T(int i, int bit)
            {
                if (Out != null) Out.Put(bit, P[i]);
                else if (Count != null) Count[i * 2 + bit]++;
                else Cost += BitCost[bit == 0 ? P[i] : 256 - P[i]];
            }
            public void Fixed(int bit, int prob)
            {
                if (Out != null) Out.Put(bit, prob);
                else if (Count == null) Cost += BitCost[bit == 0 ? prob : 256 - prob];
            }
        }

        static readonly double[] BitCost = MakeBitCost();
        static double[] MakeBitCost()
        {
            double[] c = new double[257];
            for (int i = 0; i <= 256; i++) c[i] = -Math.Log(Math.Max(i, 1) / 256.0, 2);
            return c;
        }

        /// <summary>Writes one 4x4 block of levels (natural order). Returns 1 if it is non-empty.</summary>
        static int PutBlock(Sink s, int type, int ctx, int first, int[] lv, int off)
        {
            int eob = first;
            for (int i = 15; i >= first; i--) if (lv[off + Zigzag[i]] != 0) { eob = i + 1; break; }
            int n = first;
            int pi = ((type * 8 + Bands[n]) * 3 + ctx) * 11;
            if (eob == first) { s.T(pi, 0); return 0; }
            s.T(pi, 1);
            while (true)
            {
                int c = lv[off + Zigzag[n]];
                while (c == 0)
                {
                    s.T(pi + 1, 0);
                    pi = (type * 8 + Bands[++n]) * 33;
                    c = lv[off + Zigzag[n]];
                }
                s.T(pi + 1, 1);
                int v = c < 0 ? -c : c;
                int next = (type * 8 + Bands[n + 1]) * 33;
                if (v == 1) { s.T(pi + 2, 0); next += 11; }
                else { s.T(pi + 2, 1); PutLarge(s, pi, v); next += 22; }
                s.Fixed(c < 0 ? 1 : 0, 128);
                pi = next;
                if (++n == 16) return 1;
                if (n >= eob) { s.T(pi, 0); return 1; }
                s.T(pi, 1);
            }
        }

        static void PutLarge(Sink s, int pi, int v)
        {
            if (v <= 4)
            {
                s.T(pi + 3, 0);
                if (v == 2) s.T(pi + 4, 0); else { s.T(pi + 4, 1); s.T(pi + 5, v - 3); }
            }
            else if (v <= 10)
            {
                s.T(pi + 3, 1); s.T(pi + 6, 0);
                if (v <= 6) { s.T(pi + 7, 0); s.Fixed(v - 5, 159); }
                else { s.T(pi + 7, 1); s.Fixed((v - 7) >> 1, 165); s.Fixed((v - 7) & 1, 145); }
            }
            else
            {
                s.T(pi + 3, 1); s.T(pi + 6, 1);
                int cat = v < 19 ? 0 : v < 35 ? 1 : v < 67 ? 2 : 3;
                s.T(pi + 8, cat >> 1); s.T(pi + 9 + (cat >> 1), cat & 1);
                int extra = v - 3 - (8 << cat); byte[] tab = Cat[cat];
                for (int i = 0; i < tab.Length; i++) s.Fixed((extra >> (tab.Length - 1 - i)) & 1, tab[i]);
            }
        }

        static void Fdct(byte[] src, int so, int stride, byte[] pred, int po, int[] o, int oo, int[] tmp)
        {
            for (int i = 0; i < 4; i++, so += stride, po += BPS)
            {
                int d0 = src[so] - pred[po], d1 = src[so + 1] - pred[po + 1], d2 = src[so + 2] - pred[po + 2], d3 = src[so + 3] - pred[po + 3];
                int a = (d0 + d3) * 8, b = (d1 + d2) * 8, c = (d1 - d2) * 8, d = (d0 - d3) * 8;
                tmp[i * 4] = a + b; tmp[i * 4 + 2] = a - b;
                tmp[i * 4 + 1] = (c * 2217 + d * 5352 + 14500) >> 12;
                tmp[i * 4 + 3] = (d * 2217 - c * 5352 + 7500) >> 12;
            }
            for (int i = 0; i < 4; i++)
            {
                int a = tmp[i] + tmp[12 + i], b = tmp[4 + i] + tmp[8 + i], c = tmp[4 + i] - tmp[8 + i], d = tmp[i] - tmp[12 + i];
                o[oo + i] = (a + b + 7) >> 4; o[oo + 8 + i] = (a - b + 7) >> 4;
                o[oo + 4 + i] = ((c * 2217 + d * 5352 + 12000) >> 16) + (d != 0 ? 1 : 0);
                o[oo + 12 + i] = (d * 2217 - c * 5352 + 51000) >> 16;
            }
        }

        static void Fwht(int[] inp, int[] o, int[] tmp)
        {
            for (int i = 0; i < 4; i++)
            {
                int r = i * 64;
                int a = (inp[r] + inp[r + 32]) << 2, d = (inp[r + 16] + inp[r + 48]) << 2;
                int c = (inp[r + 16] - inp[r + 48]) << 2, b = (inp[r] - inp[r + 32]) << 2;
                tmp[i * 4] = a + d + (a != 0 ? 1 : 0); tmp[i * 4 + 1] = b + c; tmp[i * 4 + 2] = b - c; tmp[i * 4 + 3] = a - d;
            }
            for (int i = 0; i < 4; i++)
            {
                int a = tmp[i] + tmp[8 + i], d = tmp[4 + i] + tmp[12 + i], c = tmp[4 + i] - tmp[12 + i], b = tmp[i] - tmp[8 + i];
                int a2 = a + d, b2 = b + c, c2 = b - c, d2 = a - d;
                o[i] = (a2 + (a2 < 0 ? 1 : 0) + 3) >> 3; o[4 + i] = (b2 + (b2 < 0 ? 1 : 0) + 3) >> 3;
                o[8 + i] = (c2 + (c2 < 0 ? 1 : 0) + 3) >> 3; o[12 + i] = (d2 + (d2 < 0 ? 1 : 0) + 3) >> 3;
            }
        }

        /// <summary>Quantises co[] into levels lv[] and replaces co[] with the dequantised values.</summary>
        static void Quant(int[] co, int[] lv, int off, int first, int dqDc, int dqAc, int biasDc, int biasAc)
        {
            for (int i = first; i < 16; i++)
            {
                int q = i == 0 ? dqDc : dqAc, c = co[off + i];
                int v = ((c < 0 ? -c : c) * 256 + q * (i == 0 ? biasDc : biasAc)) / (q * 256);
                if (v > 2047) v = 2047;
                if (c < 0) v = -v;
                lv[off + i] = v; co[off + i] = v * q;
            }
        }

        static long Sse(byte[] src, int so, int stride, byte[] yuv, int d, int size)
        {
            long e = 0;
            for (int y = 0; y < size; y++, so += stride, d += BPS)
                for (int x = 0; x < size; x++) { int t = src[so + x] - yuv[d + x]; e += t * t; }
            return e;
        }

        static void CopyBlock(byte[] s, int so, int ss, byte[] d, int dp, int ds, int size)
        { for (int y = 0; y < size; y++) Buffer.BlockCopy(s, so + y * ss, d, dp + y * ds, size); }

        // Cost of signalling each mode (tree probabilities of key frames)
        static double ModeCost16(int m)
        {
            double c = BitCost[256 - 145];
            if (m == 1 || m == 3) return c + BitCost[256 - 156] + BitCost[128];
            return c + BitCost[156] + BitCost[m == 2 ? 256 - 163 : 163];
        }

        static void PutBMode(BoolWriter bw, int pb, int m)
        {
            byte[] bp = WebpTables.BModesProba;
            bw.Put(m != 0 ? 1 : 0, bp[pb]); if (m == 0) return;
            bw.Put(m != 1 ? 1 : 0, bp[pb + 1]); if (m == 1) return;
            bw.Put(m != 2 ? 1 : 0, bp[pb + 2]); if (m == 2) return;
            bw.Put(m >= 6 ? 1 : 0, bp[pb + 3]);
            if (m < 6) { bw.Put(m != 3 ? 1 : 0, bp[pb + 4]); if (m != 3) bw.Put(m != 4 ? 1 : 0, bp[pb + 5]); return; }
            bw.Put(m != 6 ? 1 : 0, bp[pb + 6]); if (m == 6) return;
            bw.Put(m != 7 ? 1 : 0, bp[pb + 7]); if (m == 7) return;
            bw.Put(m != 8 ? 1 : 0, bp[pb + 8]);
        }

        static double BModeCost(int pb, int m)
        {
            byte[] bp = WebpTables.BModesProba;
            int[] path = BPaths[m]; double c = 0;
            for (int i = 0; i < path.Length; i += 2) { int p = bp[pb + path[i]]; c += BitCost[path[i + 1] == 0 ? p : 256 - p]; }
            return c;
        }

        // (node, bit) pairs for every 4x4 mode
        static readonly int[][] BPaths = {
            new int[] { 0,0 }, new int[] { 0,1, 1,0 }, new int[] { 0,1, 1,1, 2,0 },
            new int[] { 0,1, 1,1, 2,1, 3,0, 4,0 }, new int[] { 0,1, 1,1, 2,1, 3,0, 4,1, 5,0 }, new int[] { 0,1, 1,1, 2,1, 3,0, 4,1, 5,1 },
            new int[] { 0,1, 1,1, 2,1, 3,1, 6,0 }, new int[] { 0,1, 1,1, 2,1, 3,1, 6,1, 7,0 },
            new int[] { 0,1, 1,1, 2,1, 3,1, 6,1, 7,1, 8,0 }, new int[] { 0,1, 1,1, 2,1, 3,1, 6,1, 7,1, 8,1 } };

        /// <summary>Loads the neighbouring reconstructed pixels exactly as the decoder does.</summary>
        static void Borders(byte[] yuv, byte[] P, int off, int stride, int size, int mbx, int mby)
        {
            int x0 = mbx * size, y0 = mby * size;
            for (int j = 0; j < size; j++) yuv[off + j * BPS - 1] = mbx > 0 ? P[(y0 + j) * stride + x0 - 1] : (byte)129;
            if (mby > 0)
            {
                yuv[off - BPS - 1] = mbx > 0 ? P[(y0 - 1) * stride + x0 - 1] : (byte)129;
                Buffer.BlockCopy(P, (y0 - 1) * stride + x0, yuv, off - BPS, size);
            }
            else for (int i = -1; i < size; i++) yuv[off - BPS + i] = 127;
            if (size != 16) return;
            for (int i = 0; i < 4; i++)
                yuv[off - BPS + 16 + i] = mby == 0 ? (byte)127 : P[(y0 - 1) * stride + (x0 + 16 < stride ? x0 + 16 + i : x0 + 15)];
            for (int k = 1; k <= 3; k++) for (int i = 0; i < 4; i++) yuv[off - BPS + 16 + i + 4 * k * BPS] = yuv[off - BPS + 16 + i];
        }

        sealed class Mb
        {
            public bool I4, Skip; public int YMode, UvMode; public byte[] Modes;
            public short[] Lv; // 24 blocks of 16 levels + 16 Y2 levels
        }

        // non-zero flags of the neighbouring blocks: 4 Y, 2 U, 2 V, 1 Y2
        const int NZ = 9;

        static void PutResiduals(Sink s, Mb mb, int[] lv, int[] top, int to, int[] left)
        {
            if (!mb.I4) top[to + 8] = left[8] = PutBlock(s, 1, top[to + 8] + left[8], 0, lv, 384);
            int first = mb.I4 ? 0 : 1, type = mb.I4 ? 3 : 0;
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    top[to + x] = left[y] = PutBlock(s, type, top[to + x] + left[y], first, lv, (y * 4 + x) * 16);
            for (int ch = 0; ch < 4; ch += 2)
                for (int y = 0; y < 2; y++)
                    for (int x = 0; x < 2; x++)
                        top[to + 4 + ch + x] = left[4 + ch + y] = PutBlock(s, 2, top[to + 4 + ch + x] + left[4 + ch + y], 0, lv, (16 + ch * 2 + y * 2 + x) * 16);
        }

        public static byte[] Encode(int[] argb, int w, int h, int quality, int effort, out byte[] alph)
        {
            double qf = (quality < 0 ? 0 : quality > 100 ? 100 : quality) / 100.0;
            double lin = qf < 0.75 ? qf * (2.0 / 3.0) : 2 * qf - 1;
            int q = Clip((int)(127 * (1 - Math.Pow(lin, 1.0 / 3.0)) + 0.5), 127);
            int y1dc = WebpTables.DcTable[q], y1ac = WebpTables.AcTable[q];
            int y2dc = WebpTables.DcTable[q] * 2, y2ac = Math.Max(8, (WebpTables.AcTable[q] * 101581) >> 16);
            int uvdc = WebpTables.DcTable[Math.Min(q, 117)], uvac = y1ac;
            double lambda = 0.03 * y1ac * y1ac;
            bool tryI4 = effort > 1;

            int mbw = (w + 15) >> 4, mbh = (h + 15) >> 4;
            int ys = mbw * 16, uvs = mbw * 8;
            byte[] sy, su, sv;
            ToYuv(argb, w, h, ys, mbh * 16, out sy, out su, out sv);
            byte[] ry = new byte[sy.Length], ru = new byte[su.Length], rv = new byte[sv.Length];

            byte[] yuv = new byte[BPS * 17 + BPS * 9], best16 = new byte[256], best4 = new byte[16], best4All = new byte[256];
            byte[] bestU = new byte[64], bestV = new byte[64];
            int[] co = new int[400], lv = new int[400], tmp = new int[16], dc = new int[16], y2 = new int[16];
            int[] bestLv = new int[400], lv4 = new int[400];
            int[] top = new int[mbw * NZ], left = new int[NZ], nzT = new int[4], nzL = new int[4];
            int[] intraT = new int[4 * mbw], intraL = new int[4];
            Mb[] mbs = new Mb[mbw * mbh];
            Sink cost = new Sink(); cost.P = WebpTables.CoeffsProba0;

            for (int mby = 0; mby < mbh; mby++)
            {
                Array.Clear(left, 0, NZ); Array.Clear(intraL, 0, 4);
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    Mb mb = new Mb(); mbs[mby * mbw + mbx] = mb;
                    int to = mbx * NZ;
                    int src = mby * 16 * ys + mbx * 16;
                    Borders(yuv, ry, YOFF, ys, 16, mbx, mby);
                    Borders(yuv, ru, UOFF, uvs, 8, mbx, mby);
                    Borders(yuv, rv, VOFF, uvs, 8, mbx, mby);

                    // ---- 16x16 luma
                    double score16 = double.MaxValue;
                    for (int m = 0; m < 4; m++)
                    {
                        Pred16(yuv, YOFF, m, mbx, mby);
                        for (int b = 0; b < 16; b++)
                        {
                            int bx = (b & 3) * 4, by = (b >> 2) * 4;
                            Fdct(sy, src + by * ys + bx, ys, yuv, YOFF + by * BPS + bx, co, b * 16, tmp);
                            dc[b] = co[b * 16];
                        }
                        Fwht(co, y2, tmp);
                        Quant(y2, lv, 0, 0, y2dc, y2ac, 96, 108);
                        Array.Copy(lv, 0, lv, 384, 16);
                        Wht(y2, co, tmp);
                        for (int b = 0; b < 16; b++)
                        {
                            Quant(co, lv, b * 16, 1, y1dc, y1ac, 96, 110);
                            lv[b * 16] = 0;
                            Idct(co, b * 16, yuv, YOFF + (b >> 2) * 4 * BPS + (b & 3) * 4, tmp);
                        }
                        cost.Cost = ModeCost16(m);
                        PutBlock(cost, 1, top[to + 8] + left[8], 0, lv, 384);
                        for (int i = 0; i < 4; i++) { nzT[i] = top[to + i]; nzL[i] = left[i]; }
                        for (int b = 0; b < 16; b++) nzT[b & 3] = nzL[b >> 2] = PutBlock(cost, 0, nzT[b & 3] + nzL[b >> 2], 1, lv, b * 16);
                        double score = Sse(sy, src, ys, yuv, YOFF, 16) + lambda * cost.Cost;
                        if (score < score16)
                        {
                            score16 = score; mb.YMode = m;
                            CopyBlock(yuv, YOFF, BPS, best16, 0, 16, 16);
                            Array.Copy(lv, 0, bestLv, 0, 256); Array.Copy(lv, 384, bestLv, 384, 16);
                        }
                    }

                    // ---- 4x4 luma
                    if (tryI4)
                    {
                        double score4 = lambda * BitCost[145];
                        byte[] modes = new byte[16];
                        for (int i = 0; i < 4; i++) { nzT[i] = top[to + i]; nzL[i] = left[i]; }
                        for (int b = 0; b < 16 && score4 < score16; b++)
                        {
                            int bx = b & 3, by = b >> 2;
                            int d = YOFF + by * 4 * BPS + bx * 4, so = src + by * 4 * ys + bx * 4;
                            int above = by > 0 ? modes[b - 4] : intraT[4 * mbx + bx];
                            int before = bx > 0 ? modes[b - 1] : intraL[by];
                            int pb = (above * 10 + before) * 9;
                            double bestB = double.MaxValue; int bestNz = 0;
                            for (int m = 0; m < 10; m++)
                            {
                                Pred4(yuv, d, m);
                                Fdct(sy, so, ys, yuv, d, co, b * 16, tmp);
                                Quant(co, lv, b * 16, 0, y1dc, y1ac, 96, 110);
                                Idct(co, b * 16, yuv, d, tmp);
                                cost.Cost = BModeCost(pb, m);
                                int nz = PutBlock(cost, 3, nzT[bx] + nzL[by], 0, lv, b * 16);
                                double score = Sse(sy, so, ys, yuv, d, 4) + lambda * cost.Cost;
                                if (score < bestB)
                                {
                                    bestB = score; bestNz = nz; modes[b] = (byte)m;
                                    CopyBlock(yuv, d, BPS, best4, 0, 4, 4);
                                    Array.Copy(lv, b * 16, lv4, b * 16, 16);
                                }
                            }
                            CopyBlock(best4, 0, 4, yuv, d, BPS, 4);
                            nzT[bx] = nzL[by] = bestNz;
                            score4 += bestB;
                        }
                        if (score4 < score16) { mb.I4 = true; mb.Modes = modes; CopyBlock(yuv, YOFF, BPS, best4All, 0, 16, 16); }
                    }
                    if (mb.I4) Array.Copy(lv4, 0, bestLv, 0, 256);
                    CopyBlock(mb.I4 ? best4All : best16, 0, 16, ry, src, ys, 16);
                    for (int i = 0; i < 4; i++)
                    {
                        intraT[4 * mbx + i] = mb.I4 ? mb.Modes[12 + i] : mb.YMode;
                        intraL[i] = mb.I4 ? mb.Modes[i * 4 + 3] : mb.YMode;
                    }

                    // ---- chroma
                    int cs = mby * 8 * uvs + mbx * 8;
                    double scoreUv = double.MaxValue;
                    for (int m = 0; m < 4; m++)
                    {
                        Pred8(yuv, UOFF, m, mbx, mby); Pred8(yuv, VOFF, m, mbx, mby);
                        cost.Cost = BitCost[m == 0 ? 142 : 256 - 142] + (m == 0 ? 0 : m == 2 ? BitCost[114] : BitCost[256 - 114] + BitCost[m == 1 ? 256 - 183 : 183]);
                        for (int b = 0; b < 8; b++)
                        {
                            int o = ((b >> 1) & 1) * 4, x = (b & 1) * 4, bi = (16 + b) * 16;
                            int d = (b < 4 ? UOFF : VOFF) + o * BPS + x;
                            Fdct(b < 4 ? su : sv, cs + o * uvs + x, uvs, yuv, d, co, bi, tmp);
                            Quant(co, lv, bi, 0, uvdc, uvac, 110, 115);
                            Idct(co, bi, yuv, d, tmp);
                        }
                        for (int ch = 0; ch < 4; ch += 2)
                        {
                            nzT[0] = top[to + 4 + ch]; nzT[1] = top[to + 5 + ch]; nzL[0] = left[4 + ch]; nzL[1] = left[5 + ch];
                            for (int b = 0; b < 4; b++) nzT[b & 1] = nzL[b >> 1] = PutBlock(cost, 2, nzT[b & 1] + nzL[b >> 1], 0, lv, (16 + ch * 2 + b) * 16);
                        }
                        double score = Sse(su, cs, uvs, yuv, UOFF, 8) + Sse(sv, cs, uvs, yuv, VOFF, 8) + lambda * cost.Cost;
                        if (score < scoreUv)
                        {
                            scoreUv = score; mb.UvMode = m;
                            CopyBlock(yuv, UOFF, BPS, bestU, 0, 8, 8); CopyBlock(yuv, VOFF, BPS, bestV, 0, 8, 8);
                            Array.Copy(lv, 256, bestLv, 256, 128);
                        }
                    }
                    CopyBlock(bestU, 0, 8, ru, cs, uvs, 8); CopyBlock(bestV, 0, 8, rv, cs, uvs, 8);

                    // ---- keep levels, update contexts
                    mb.Skip = true;
                    int count = mb.I4 ? 384 : 400;
                    for (int i = 0; i < count; i++) if (bestLv[i] != 0) { mb.Skip = false; break; }
                    if (!mb.Skip)
                    {
                        mb.Lv = new short[count];
                        for (int i = 0; i < count; i++) mb.Lv[i] = (short)bestLv[i];
                        cost.Cost = 0;
                        PutResiduals(cost, mb, bestLv, top, to, left);
                    }
                    else
                    {
                        for (int i = 0; i < 8; i++) top[to + i] = left[i] = 0;
                        if (!mb.I4) top[to + 8] = left[8] = 0;
                    }
                }
            }

            // ---- pass 1: gather statistics, pass 2: write tokens
            int skipped = 0; foreach (Mb mb in mbs) if (mb.Skip) skipped++;
            int skipP = Math.Max(1, Math.Min(255, (mbs.Length - skipped) * 256 / mbs.Length));
            Sink stats = new Sink(); stats.Count = new int[1056 * 2];
            EmitTokens(stats, mbs, mbw, lv);
            byte[] probs = new byte[1056]; bool[] update = new bool[1056];
            for (int i = 0; i < 1056; i++)
            {
                int c0 = stats.Count[i * 2], c1 = stats.Count[i * 2 + 1];
                int old = WebpTables.CoeffsProba0[i], up = WebpTables.CoeffsUpdateProba[i];
                probs[i] = (byte)old;
                if (c0 + c1 == 0) continue;
                int np = Math.Max(1, Math.Min(255, (int)((c0 * 256L + (c0 + c1) / 2) / (c0 + c1))));
                double keep = c0 * BitCost[old] + c1 * BitCost[256 - old] + BitCost[up];
                double change = c0 * BitCost[np] + c1 * BitCost[256 - np] + BitCost[256 - up] + 8;
                if (change < keep) { probs[i] = (byte)np; update[i] = true; }
            }
            Sink tokens = new Sink(); tokens.P = probs; tokens.Out = new BoolWriter();
            EmitTokens(tokens, mbs, mbw, lv);

            // ---- first partition: frame header and modes
            BoolWriter bw = new BoolWriter();
            bw.Bits(0, 2);                       // colour space, clamping
            bw.Bits(0, 1);                       // no segments
            bw.Bits(0, 1);                       // normal loop filter
            bw.Bits(Math.Min(63, q * 3 / 8), 6); // filter level
            bw.Bits(0, 3);                       // sharpness
            bw.Bits(0, 1);                       // no filter deltas
            bw.Bits(0, 2);                       // one token partition
            bw.Bits(q, 7);
            bw.Bits(0, 5);                       // no quantiser deltas
            bw.Bits(0, 1);                       // refresh entropy probs
            for (int i = 0; i < 1056; i++)
            {
                bw.Put(update[i] ? 1 : 0, WebpTables.CoeffsUpdateProba[i]);
                if (update[i]) bw.Bits(probs[i], 8);
            }
            bw.Bits(1, 1); bw.Bits(skipP, 8);
            intraT = new int[4 * mbw];
            for (int mby = 0; mby < mbh; mby++)
            {
                Array.Clear(intraL, 0, 4);
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    Mb mb = mbs[mby * mbw + mbx];
                    bw.Put(mb.Skip ? 1 : 0, skipP);
                    bw.Put(mb.I4 ? 0 : 1, 145);
                    if (!mb.I4)
                    {
                        int m = mb.YMode; bool th = m == 1 || m == 3;
                        bw.Put(th ? 1 : 0, 156);
                        if (th) bw.Put(m == 1 ? 1 : 0, 128); else bw.Put(m == 2 ? 1 : 0, 163);
                        for (int i = 0; i < 4; i++) intraT[4 * mbx + i] = intraL[i] = m;
                    }
                    else
                        for (int y = 0; y < 4; y++)
                            for (int x = 0; x < 4; x++)
                            {
                                int m = mb.Modes[y * 4 + x];
                                PutBMode(bw, (intraT[4 * mbx + x] * 10 + intraL[y]) * 9, m);
                                intraT[4 * mbx + x] = intraL[y] = m;
                            }
                    int u = mb.UvMode;
                    bw.Put(u != 0 ? 1 : 0, 142);
                    if (u != 0) { bw.Put(u != 2 ? 1 : 0, 114); if (u != 2) bw.Put(u == 1 ? 1 : 0, 183); }
                }
            }

            byte[] first = bw.Finish(), data = tokens.Out.Finish();
            if (first.Length >= (1 << 19)) throw new InvalidOperationException("Image too large for lossy WebP; use lossless or resize it.");
            byte[] r = new byte[10 + first.Length + data.Length];
            int tag = (1 << 4) | (first.Length << 5); // key frame, shown
            r[0] = (byte)tag; r[1] = (byte)(tag >> 8); r[2] = (byte)(tag >> 16);
            r[3] = 0x9d; r[4] = 0x01; r[5] = 0x2a;
            r[6] = (byte)w; r[7] = (byte)(w >> 8); r[8] = (byte)h; r[9] = (byte)(h >> 8);
            Buffer.BlockCopy(first, 0, r, 10, first.Length);
            Buffer.BlockCopy(data, 0, r, 10 + first.Length, data.Length);

            alph = EncodeAlpha(argb, w, h, effort);
            return r;
        }

        static void EmitTokens(Sink s, Mb[] mbs, int mbw, int[] lv)
        {
            int[] top = new int[mbw * NZ], left = new int[NZ];
            for (int i = 0; i < mbs.Length; i++)
            {
                Mb mb = mbs[i]; int mbx = i % mbw, to = mbx * NZ;
                if (mbx == 0) Array.Clear(left, 0, NZ);
                if (mb.Skip)
                {
                    for (int k = 0; k < 8; k++) top[to + k] = left[k] = 0;
                    if (!mb.I4) top[to + 8] = left[8] = 0;
                    continue;
                }
                for (int k = 0; k < mb.Lv.Length; k++) lv[k] = mb.Lv[k];
                PutResiduals(s, mb, lv, top, to, left);
            }
        }

        /// <summary>ALPH chunk payload, or null when the image is fully opaque.</summary>
        static byte[] EncodeAlpha(int[] argb, int w, int h, int effort)
        {
            bool any = false;
            for (int i = 0; i < argb.Length; i++) if (((uint)argb[i] >> 24) != 255) { any = true; break; }
            if (!any) return null;
            int[] g = new int[w * h];
            for (int i = 0; i < g.Length; i++) g[i] = unchecked((int)0xff000000) | (int)(((uint)argb[i] >> 24) << 8);
            bool unused;
            byte[] ll = WebpVp8lEnc.Encode(g, w, h, effort, out unused);
            const int header = 5; // the alpha stream is VP8L without its header
            bool packed = ll.Length - header < g.Length;
            byte[] r = new byte[1 + (packed ? ll.Length - header : g.Length)];
            if (packed) { r[0] = 1; Buffer.BlockCopy(ll, header, r, 1, r.Length - 1); }
            else for (int i = 0; i < g.Length; i++) r[1 + i] = (byte)((uint)argb[i] >> 24);
            return r;
        }

        /// <summary>BT.601 studio range 4:2:0, edges replicated to whole macroblocks.
        /// Chroma is weighted by alpha so hidden colours do not bleed into visible ones.</summary>
        static void ToYuv(int[] argb, int w, int h, int ys, int yh, out byte[] Y, out byte[] U, out byte[] V)
        {
            Y = new byte[ys * yh]; U = new byte[ys / 2 * (yh / 2)]; V = new byte[U.Length];
            for (int y = 0; y < yh; y++)
                for (int x = 0; x < ys; x++)
                {
                    int p = argb[Math.Min(y, h - 1) * w + Math.Min(x, w - 1)];
                    Y[y * ys + x] = (byte)((16839 * ((p >> 16) & 255) + 33059 * ((p >> 8) & 255) + 6420 * (p & 255) + 32768 + (16 << 16)) >> 16);
                }
            for (int y = 0; y < yh / 2; y++)
                for (int x = 0; x < ys / 2; x++)
                {
                    int r = 0, g = 0, b = 0, sum = 0;
                    for (int pass = 0; pass < 2 && sum == 0; pass++)
                        for (int k = 0; k < 4; k++)
                        {
                            int p = argb[Math.Min(2 * y + (k >> 1), h - 1) * w + Math.Min(2 * x + (k & 1), w - 1)];
                            int a = pass == 0 ? (int)((uint)p >> 24) : 1;
                            r += a * ((p >> 16) & 255); g += a * ((p >> 8) & 255); b += a * (p & 255); sum += a;
                        }
                    r = (r * 4 + sum / 2) / sum; g = (g * 4 + sum / 2) / sum; b = (b * 4 + sum / 2) / sum;
                    U[y * (ys / 2) + x] = C8((-9719 * r - 19081 * g + 28800 * b + (128 << 18) + (1 << 17)) >> 18);
                    V[y * (ys / 2) + x] = C8((28800 * r - 24116 * g - 4684 * b + (128 << 18) + (1 << 17)) >> 18);
                }
        }
    }

    // ====================================================================== VP8L encoder
    internal sealed class WebpBitWriter
    {
        byte[] buf = new byte[1 << 16]; int len; ulong acc; int nb;
        public void Put(int v, int n)
        {
            if (n == 0) return;
            acc |= ((ulong)(uint)v & ((1UL << n) - 1)) << nb; nb += n;
            while (nb >= 8) { if (len == buf.Length) Array.Resize(ref buf, len * 2); buf[len++] = (byte)acc; acc >>= 8; nb -= 8; }
        }
        public byte[] ToArray()
        {
            if (nb > 0) { if (len == buf.Length) Array.Resize(ref buf, len + 1); buf[len++] = (byte)acc; acc = 0; nb = 0; }
            byte[] r = new byte[len]; Buffer.BlockCopy(buf, 0, r, 0, len); return r;
        }
    }

    internal static class WebpVp8lEnc
    {
        static readonly int[] CLOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        static readonly int[] PlaneLut = MakeLut();
        static int[] MakeLut() { int[] l = new int[128]; for (int i = 0; i < 128; i++) l[i] = -1; for (int i = 0; i < 120; i++) l[WebpTables.CodeToPlane[i]] = i; return l; }
        static int DivUp(int a, int b) { return (a + b - 1) / b; }

        static uint SubPx(uint a, uint b)
        {
            uint rb = (((a & 0x00ff00ffu) | 0x01000100u) - (b & 0x00ff00ffu)) & 0x00ff00ffu;
            uint ag = ((((a >> 8) & 0x00ff00ffu) | 0x01000100u) - ((b >> 8) & 0x00ff00ffu)) & 0x00ff00ffu;
            return rb | (ag << 8);
        }

        public static byte[] Encode(int[] argb, int w, int h, int effort, out bool hasAlpha)
        {
            hasAlpha = false;
            for (int i = 0; i < argb.Length; i++) if (((uint)argb[i] >> 24) != 255) { hasAlpha = true; break; }
            WebpBitWriter bw = new WebpBitWriter();
            bw.Put(0x2f, 8); bw.Put(w - 1, 14); bw.Put(h - 1, 14); bw.Put(hasAlpha ? 1 : 0, 1); bw.Put(0, 3);
            effort = effort < 0 ? 0 : effort > 9 ? 9 : effort;

            // palette?
            Dictionary<int, int> pal = new Dictionary<int, int>(); List<int> colors = new List<int>();
            for (int i = 0; i < argb.Length; i++)
            {
                if (!pal.ContainsKey(argb[i])) { if (colors.Count == 256) { pal = null; break; } pal[argb[i]] = colors.Count; colors.Add(argb[i]); }
            }
            int[] pix; int curW = w;
            if (pal != null)
            {
                int n = colors.Count; int bits = n > 16 ? 0 : n > 4 ? 1 : n > 2 ? 2 : 3;
                bw.Put(1, 1); bw.Put(3, 2); bw.Put(n - 1, 8);
                int[] delta = new int[n]; delta[0] = colors[0];
                for (int i = 1; i < n; i++) delta[i] = (int)SubPx((uint)colors[i], (uint)colors[i - 1]);
                WriteImage(bw, delta, n, 1, false, effort);
                int pw = DivUp(w, 1 << bits); pix = new int[pw * h];
                for (int i = 0; i < pix.Length; i++) pix[i] = unchecked((int)0xff000000);
                int bpp = 8 >> bits, cnt = 1 << bits;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        pix[y * pw + (x >> bits)] |= pal[argb[y * w + x]] << (8 + (x & (cnt - 1)) * bpp);
                curW = pw;
            }
            else
            {
                pix = (int[])argb.Clone();
                // subtract green
                bw.Put(1, 1); bw.Put(2, 2);
                for (int i = 0; i < pix.Length; i++)
                {
                    uint px = (uint)pix[i]; uint g = (px >> 8) & 255;
                    uint rb = (((px & 0x00ff00ffu) | 0x01000100u) - ((g << 16) | g)) & 0x00ff00ffu;
                    pix[i] = (int)((px & 0xff00ff00u) | rb);
                }
                // predictor
                const int bits = 4;
                bw.Put(1, 1); bw.Put(0, 2); bw.Put(bits - 2, 3);
                int bwid = DivUp(w, 1 << bits), bhei = DivUp(h, 1 << bits);
                int[] modes = new int[bwid * bhei];
                int[] cand = effort < 2 ? new int[] { 1, 2, 11 } : effort < 5 ? new int[] { 1, 2, 3, 4, 11, 12, 13 } : new int[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 };
                int[] res = new int[pix.Length];
                for (int by = 0; by < bhei; by++)
                    for (int bx = 0; bx < bwid; bx++)
                    {
                        int xs = Math.Max(1, bx << bits), xe = Math.Min(w, (bx + 1) << bits), ye = Math.Min(h, (by + 1) << bits), ys = Math.Max(1, by << bits);
                        int best = 1; long bestCost = long.MaxValue;
                        if (xs < xe && ys < ye)
                            foreach (int m in cand)
                            {
                                long cost = 0;
                                for (int y = ys; y < ye && cost < bestCost; y++)
                                    for (int x = xs; x < xe; x++)
                                    {
                                        int i = y * w + x;
                                        uint r = SubPx((uint)pix[i], WebpVp8l.Predict(m, (uint)pix[i - 1], (uint)pix[i - w], (uint)pix[i - w + 1], (uint)pix[i - w - 1]));
                                        for (int s = 0; s < 32; s += 8) { int c = (int)((r >> s) & 255); cost += c < 128 ? c : 256 - c; }
                                    }
                                if (cost < bestCost) { bestCost = cost; best = m; }
                            }
                        modes[by * bwid + bx] = unchecked((int)0xff000000) | (best << 8);
                    }
                res[0] = (int)SubPx((uint)pix[0], 0xff000000u);
                for (int x = 1; x < w; x++) res[x] = (int)SubPx((uint)pix[x], (uint)pix[x - 1]);
                for (int y = 1; y < h; y++)
                {
                    res[y * w] = (int)SubPx((uint)pix[y * w], (uint)pix[(y - 1) * w]);
                    for (int x = 1; x < w; x++)
                    {
                        int i = y * w + x; int m = (modes[(y >> bits) * bwid + (x >> bits)] >> 8) & 15;
                        res[i] = (int)SubPx((uint)pix[i], WebpVp8l.Predict(m, (uint)pix[i - 1], (uint)pix[i - w], (uint)pix[i - w + 1], (uint)pix[i - w - 1]));
                    }
                }
                WriteImage(bw, modes, bwid, bhei, false, effort);
                pix = res;
            }
            bw.Put(0, 1); // end of transforms
            WriteImage(bw, pix, curW, h, true, effort);
            return bw.ToArray();
        }

        // ---- entropy coding
        static void PrefixEncode(int value, out int code, out int extraBits, out int extraVal)
        {
            int d = value - 1;
            if (d < 2) { code = d; extraBits = 0; extraVal = 0; return; }
            int hb = 31; while (((d >> hb) & 1) == 0) hb--;
            int second = (d >> (hb - 1)) & 1;
            extraBits = hb - 1; extraVal = d & ((1 << extraBits) - 1); code = 2 * hb + second;
        }

        static int DistToCode(int dist, int w)
        {
            int yo = dist / w, xo = dist - yo * w;
            if (xo <= 8 && yo < 8) { int c = PlaneLut[yo * 16 + 8 - xo]; if (c >= 0) return c + 1; }
            else if (xo > w - 8 && yo < 7) { int c = PlaneLut[(yo + 1) * 16 + 8 + (w - xo)]; if (c >= 0) return c + 1; }
            return dist + 120;
        }

        static int Rev(int code, int len) { int r = 0; for (int i = 0; i < len; i++) { r = (r << 1) | (code & 1); code >>= 1; } return r; }

        static void MakeLengths(int[] hist, int n, int limit, int[] lens)
        {
            Array.Clear(lens, 0, lens.Length);
            int m = 0; for (int i = 0; i < n; i++) if (hist[i] > 0) m++;
            if (m == 0) return;
            if (m == 1) { for (int i = 0; i < n; i++) if (hist[i] > 0) lens[i] = 1; return; }
            int[] sym = new int[m]; long[] cnt = new long[m];
            for (int cmin = 1; ; cmin <<= 1)
            {
                int k = 0;
                for (int i = 0; i < n; i++) if (hist[i] > 0) { sym[k] = i; cnt[k] = Math.Max(hist[i], cmin); k++; }
                long[] keys = (long[])cnt.Clone(); int[] ord = (int[])sym.Clone();
                Array.Sort(keys, ord);
                long[] wt = new long[2 * m]; int[] par = new int[2 * m];
                for (int i = 0; i < m; i++) wt[i] = keys[i];
                int a = 0, b = m, next = m;
                for (int s = 0; s < m - 1; s++)
                {
                    int x, y;
                    if (a < m && (b >= next || wt[a] <= wt[b])) x = a++; else x = b++;
                    if (a < m && (b >= next || wt[a] <= wt[b])) y = a++; else y = b++;
                    wt[next] = wt[x] + wt[y]; par[x] = next; par[y] = next; next++;
                }
                int[] depth = new int[next]; int maxd = 0;
                for (int i = next - 2; i >= 0; i--) depth[i] = depth[par[i]] + 1;
                for (int i = 0; i < m; i++) if (depth[i] > maxd) maxd = depth[i];
                if (maxd <= limit) { for (int i = 0; i < m; i++) lens[ord[i]] = depth[i]; return; }
            }
        }

        static void CanonCodes(int[] lens, int n, int[] codes)
        {
            int[] cnt = new int[16]; for (int i = 0; i < n; i++) cnt[lens[i]]++; cnt[0] = 0;
            int[] next = new int[16]; int c = 0;
            for (int l = 1; l < 16; l++) { c = (c + cnt[l - 1]) << 1; next[l] = c; }
            for (int i = 0; i < n; i++) if (lens[i] > 0) codes[i] = Rev(next[lens[i]]++, lens[i]);
        }

        /// <summary>Writes the code description; returns true if symbols take zero bits (single-symbol code).</summary>
        static bool WriteCode(WebpBitWriter bw, int[] lens, int n)
        {
            int used = 0, s0 = -1, s1 = -1;
            for (int i = 0; i < n; i++) if (lens[i] > 0) { used++; if (s0 < 0) s0 = i; else if (s1 < 0) s1 = i; }
            if (used == 0) { bw.Put(1, 1); bw.Put(0, 1); bw.Put(0, 1); bw.Put(0, 1); return true; }
            if (used <= 2 && s0 < 256 && (used == 1 || s1 < 256))
            {
                bw.Put(1, 1); bw.Put(used - 1, 1);
                if (s0 <= 1) { bw.Put(0, 1); bw.Put(s0, 1); } else { bw.Put(1, 1); bw.Put(s0, 8); }
                if (used == 2) bw.Put(s1, 8);
                return used == 1;
            }
            bw.Put(0, 1);
            // RLE tokens
            List<int> tk = new List<int>(); // sym | extra<<8
            int i2 = 0;
            while (i2 < n)
            {
                int v = lens[i2], run = 1; while (i2 + run < n && lens[i2 + run] == v) run++;
                i2 += run;
                if (v == 0)
                {
                    while (run >= 3)
                    {
                        if (run >= 11) { int t = Math.Min(run, 138); tk.Add(18 | ((t - 11) << 8)); run -= t; }
                        else { int t = Math.Min(run, 10); tk.Add(17 | ((t - 3) << 8)); run -= t; }
                    }
                    while (run-- > 0) tk.Add(0);
                }
                else
                {
                    tk.Add(v); run--;
                    while (run >= 3) { int t = Math.Min(run, 6); tk.Add(16 | ((t - 3) << 8)); run -= t; }
                    while (run-- > 0) tk.Add(v);
                }
            }
            int[] hist = new int[19]; foreach (int t in tk) hist[t & 255]++;
            int[] cl = new int[19]; MakeLengths(hist, 19, 7, cl);
            int[] cc = new int[19]; CanonCodes(cl, 19, cc);
            int num = 19; while (num > 4 && cl[CLOrder[num - 1]] == 0) num--;
            bw.Put(num - 4, 4); for (int i = 0; i < num; i++) bw.Put(cl[CLOrder[i]], 3);
            bw.Put(0, 1); // no max_symbol
            int clUsed = 0; for (int i = 0; i < 19; i++) if (cl[i] > 0) clUsed++;
            foreach (int t in tk)
            {
                int s = t & 255; int ex = t >> 8;
                if (clUsed > 1) bw.Put(cc[s], cl[s]);
                if (s == 16) bw.Put(ex, 2); else if (s == 17) bw.Put(ex, 3); else if (s == 18) bw.Put(ex, 7);
            }
            return used == 1;
        }

        static void WriteImage(WebpBitWriter bw, int[] pix, int w, int h, bool level0, int effort)
        {
            int n = w * h;
            bw.Put(0, 1);              // no colour cache
            if (level0) bw.Put(0, 1);  // no meta prefix codes
            // --- LZ77
            int[] ops = new int[2 * n + 2]; int nops = 0;
            int[] head = null, prev = null; int chain = 4 + effort * 8;
            if (effort > 0 && n > 16) { head = new int[1 << 16]; for (int i = 0; i < head.Length; i++) head[i] = -1; prev = new int[n]; }
            int maxDist = (1 << 20) - 120;
            int p = 0;
            while (p < n)
            {
                int bestLen = 0, bestDist = 0;
                if (head != null && p + 2 < n)
                {
                    int hh = Hash(pix, p);
                    int j = head[hh], tries = chain;
                    while (j >= 0 && tries-- > 0)
                    {
                        int dist = p - j; if (dist > maxDist) break;
                        int l = 0, lim = Math.Min(4096, n - p);
                        while (l < lim && pix[j + l] == pix[p + l]) l++;
                        if (l > bestLen) { bestLen = l; bestDist = dist; if (l == lim) break; }
                        j = prev[j];
                    }
                }
                if (bestLen >= 3)
                {
                    ops[nops++] = bestLen; ops[nops++] = DistToCode(bestDist, w);
                    for (int k = 0; k < bestLen; k++) { int q = p + k; if (head != null && q + 2 < n) { int hh = Hash(pix, q); prev[q] = head[hh]; head[hh] = q; } }
                    p += bestLen;
                }
                else
                {
                    ops[nops++] = pix[p]; ops[nops++] = -1;
                    if (head != null && p + 2 < n) { int hh = Hash(pix, p); prev[p] = head[hh]; head[hh] = p; }
                    p++;
                }
            }
            // --- histograms
            int[][] hist = { new int[280], new int[256], new int[256], new int[256], new int[40] };
            int c, eb, ev;
            for (int i = 0; i < nops; i += 2)
            {
                if (ops[i + 1] < 0)
                {
                    uint a = (uint)ops[i]; hist[0][(a >> 8) & 255]++; hist[1][(a >> 16) & 255]++; hist[2][a & 255]++; hist[3][a >> 24]++;
                }
                else
                {
                    PrefixEncode(ops[i], out c, out eb, out ev); hist[0][256 + c]++;
                    PrefixEncode(ops[i + 1], out c, out eb, out ev); hist[4][c]++;
                }
            }
            int[] sizes = { 280, 256, 256, 256, 40 };
            int[][] lens = new int[5][], codes = new int[5][]; bool[] zero = new bool[5];
            for (int t = 0; t < 5; t++)
            {
                lens[t] = new int[sizes[t]]; codes[t] = new int[sizes[t]];
                MakeLengths(hist[t], sizes[t], 15, lens[t]);
                CanonCodes(lens[t], sizes[t], codes[t]);
                zero[t] = WriteCode(bw, lens[t], sizes[t]);
            }
            // --- data
            for (int i = 0; i < nops; i += 2)
            {
                if (ops[i + 1] < 0)
                {
                    uint a = (uint)ops[i];
                    Emit(bw, lens, codes, zero, 0, (int)((a >> 8) & 255)); Emit(bw, lens, codes, zero, 1, (int)((a >> 16) & 255));
                    Emit(bw, lens, codes, zero, 2, (int)(a & 255)); Emit(bw, lens, codes, zero, 3, (int)(a >> 24));
                }
                else
                {
                    PrefixEncode(ops[i], out c, out eb, out ev); Emit(bw, lens, codes, zero, 0, 256 + c); bw.Put(ev, eb);
                    PrefixEncode(ops[i + 1], out c, out eb, out ev); Emit(bw, lens, codes, zero, 4, c); bw.Put(ev, eb);
                }
            }
        }

        static void Emit(WebpBitWriter bw, int[][] lens, int[][] codes, bool[] zero, int t, int s)
        {
            if (!zero[t]) bw.Put(codes[t][s], lens[t][s]);
        }

        static int Hash(int[] a, int p)
        {
            uint h = (uint)a[p] * 0x1e35a7bdu ^ (uint)a[p + 1] * 0x9e3779b1u ^ (uint)a[p + 2] * 0x85ebca6bu;
            return (int)(h >> 16);
        }
    }
}