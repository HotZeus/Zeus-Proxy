namespace Zeus.Core;

/// <summary>One frame of the game window's client area (BGRA, top row first). Kept in memory only.</summary>
public sealed record ScreenFrame(int Width, int Height, byte[] Pixels);

/// <summary>
/// Where the world sits on the screen: world tile (tx, ty) covers the screen rectangle starting at
/// (OriginX + tx × Scale, OriginY + ty × Scale). Found from the image alone, so it is exact whatever
/// the zoom or the camera is doing.
/// </summary>
public sealed record ScreenFit(double Scale, double OriginX, double OriginY, double Score, double Margin, int Edges)
{
    public (int X, int Y) Tile(double screenX, double screenY) =>
        ((int)Math.Floor((screenX - OriginX) / Scale), (int)Math.Floor((screenY - OriginY) / Scale));
}

/// <summary>
/// Turns a click in the game window into a world tile from the window's image.
/// 1. The tile size: the world is drawn from tiles, so the image repeats itself every tile; the
///    autocorrelation of the image peaks at every multiple of the tile size.
/// 2. The position: wherever two different blocks touch in the world map, the image has an edge.
///    The alignment whose predicted edges fall on real edges is the one on screen.
/// 3. Sub-pixel: the measured edge positions are fitted to a line (origin and tile size).
/// </summary>
public static class ScreenLocator
{
    private const double MinScale = 4, MaxScale = 220;
    internal static bool Debug;

    /// <summary>Key of what is drawn in a tile; 0 = nothing (the backdrop shows through).</summary>
    public static int[] Keys(WorldMap map)
    {
        var keys = new int[map.Width * map.Height];
        for (int i = 0; i < keys.Length; i++)
        {
            var t = map.Tiles[i];
            keys[i] = t.Foreground == 0 && t.Background == 0 ? 0 : (t.Foreground << 16 | t.Background) + 1;
        }
        return keys;
    }

    /// <summary>
    /// Finds the world on the screen. <paramref name="playerX"/>/<paramref name="playerY"/> (tiles) only
    /// limit the search to alignments that keep the player on screen. Null when the image does not
    /// decide it clearly; <paramref name="note"/> says why (diagnostic log).
    /// </summary>
    public static ScreenFit? Locate(ScreenFrame frame, int[] keys, int mapWidth, int mapHeight, double playerX, double playerY, out string note)
    {
        note = "";
        if (frame.Width < 64 || frame.Height < 64 || frame.Pixels.Length < frame.Width * frame.Height * 4) { note = "görüntü yok"; return null; }
        var image = new Gradients(frame);
        var groups = new Groups(keys);
        var scales = Scales(image, out string scaleNote);
        if (scales.Count == 0) { note = "karo boyutu ölçülemedi" + scaleNote; return null; }
        ScreenFit? best = null; double bestRank = double.MinValue, neighbour = 0;
        foreach (double s in scales)
        {
            var fit = Align(image, keys, groups, mapWidth, mapHeight, s, playerX, playerY, out double second);
            // Tiles of the same block must look alike (appearance) AND the map's edges must be there
            // (evidence): a wrong size can score on one of them, rarely on both.
            double rank = fit == null ? double.MinValue : Math.Max(0, fit.Score) * Math.Max(0, fit.Margin);
            if (Debug) Console.WriteLine($"    hizalama ölçek {s:0.000}: {(fit == null ? "-" : $"köken {fit.OriginX:0.00},{fit.OriginY:0.00} uyum {fit.Score:0.000} komşu {second:0.000} kenar {fit.Margin:0} karo {fit.Edges} sıra {rank:0}")}");
            // A handful of tiles proves nothing: such a size shows almost none of the world.
            if (fit == null || fit.Edges < 40) continue;
            if (rank > bestRank) { bestRank = rank; best = fit; neighbour = second; }
        }
        if (best == null) { note = $"hizalama bulunamadı (ölçek adayları {string.Join("/", scales.Select(s => s.ToString("0.00")))})"; return null; }
        double gap = best.Score - neighbour;
        note = $"ölçek {best.Scale:0.000}, köken {best.OriginX:0.0},{best.OriginY:0.0}, uyum {best.Score:0.00}, komşu farkı {gap:0.00}, karo {best.Edges}";
        best = best with { Margin = gap };
        // The tiles must look clearly more alike here than one tile off in any direction.
        if (best.Score < 0.15 || gap < 0.08) { note += " (belirsiz)"; return null; }
        return best;
    }

    /// <summary>Tile size candidates of a frame (diagnostics and tests).</summary>
    public static List<double> MeasureScale(ScreenFrame frame, out string note) => Scales(new Gradients(frame), out note);

    // ---------------------------------------------------------------- image

    private sealed class Gradients
    {
        public readonly int W, H;
        public readonly float[] Gx, Gy, Luma;
        public readonly byte[] Px;
        public Gradients(ScreenFrame f)
        {
            W = f.Width; H = f.Height;
            Gx = new float[W * H]; Gy = new float[W * H]; Luma = new float[W * H];
            var p = f.Pixels; Px = p;
            for (int y = 0; y < H; y++)
            {
                int row = y * W;
                for (int x = 0; x < W; x++)
                {
                    int i = (row + x) * 4;
                    Luma[row + x] = p[i] + p[i + 1] + p[i + 2];
                    if (x > 0)
                    {
                        int j = i - 4;
                        Gx[row + x] = Math.Abs(p[i] - p[j]) + Math.Abs(p[i + 1] - p[j + 1]) + Math.Abs(p[i + 2] - p[j + 2]);
                    }
                    if (y > 0)
                    {
                        int j = i - W * 4;
                        Gy[row + x] = Math.Abs(p[i] - p[j]) + Math.Abs(p[i + 1] - p[j + 1]) + Math.Abs(p[i + 2] - p[j + 2]);
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- 1. tile size

    /// <summary>Tile size candidates, best first (the true size and, when unclear, its half/double).</summary>
    private static List<double> Scales(Gradients g, out string note)
    {
        note = "";
        double[] acx = Autocorrelation(g, horizontal: true), acy = Autocorrelation(g, horizontal: false);
        double Peak(double[] ac, double lag)
        {
            if (lag < 2 || lag + 2 >= ac.Length) return double.NaN;
            return At(ac, lag) - 0.5 * (At(ac, lag - 1.5) + At(ac, lag + 1.5));
        }
        double Mean(double[] ac, double s)
        {
            double sum = 0; int n = 0;
            for (double lag = s; lag + 2 < ac.Length; lag += s) { double v = Peak(ac, lag); if (!double.IsNaN(v)) { sum += v; n++; } }
            // Mean peak height weighted by √count: a multiple of the tile size has as high peaks but
            // fewer of them, half the tile size twice as many but half as high.
            return n >= 2 ? sum / Math.Sqrt(n) : double.NaN;
        }
        var all = new List<(double S, double V)>();
        double top = MaxScale;
        for (double s = MinScale; s <= top; s *= 1.0015)
        {
            double vx = Mean(acx, s), vy = Mean(acy, s);
            double v = double.IsNaN(vx) ? vy : double.IsNaN(vy) ? vx : vx + vy;
            if (!double.IsNaN(v)) all.Add((s, v));
        }
        if (all.Count == 0) return [];
        double max = all.Max(a => a.V);
        if (max <= 0) { note = " (tekrar eden desen yok)"; return []; }
        // Every multiple of the tile size scores about as well as the tile size itself; the smallest
        // strong one is the tile. Local maxima only.
        var peaks = new List<(double S, double V)>();
        for (int i = 1; i + 1 < all.Count; i++)
            if (all[i].V >= all[i - 1].V && all[i].V >= all[i + 1].V && all[i].V >= max * 0.25) peaks.Add(all[i]);
        if (peaks.Count == 0) return [];
        // Several strong sizes (a tile, its multiples, a texture's own half-tile pattern): the map
        // alignment decides. Smallest first, at most four distinct ones.
        double Both(double s) { double vx = Mean(acx, s), vy = Mean(acy, s); return (double.IsNaN(vx) ? 0 : vx) + (double.IsNaN(vy) ? 0 : vy); }
        var result = new List<double>();
        foreach (var p in peaks.OrderByDescending(p => p.V))
        {
            if (result.Any(r => Math.Abs(p.S / r - 1) < 0.03)) continue;
            result.Add(Sharpen(p.S, Both));
            if (result.Count == 4) break;
        }
        return result;
    }

    private static double Sharpen(double s, Func<double, double> score)
    {
        double best = s, bestV = score(s);
        for (double f = 0.994; f <= 1.006; f += 0.0002)
        {
            double v = score(s * f);
            if (v > bestV) { bestV = v; best = s * f; }
        }
        return best;
    }

    private static double At(double[] a, double x)
    {
        int i = (int)Math.Floor(x); double f = x - i;
        if (i < 0) return a[0];
        if (i + 1 >= a.Length) return a[^1];
        return a[i] * (1 - f) + a[i + 1] * f;
    }

    /// <summary>Normalised autocorrelation of the high-passed image along one axis (lags 0..n/2).</summary>
    private static double[] Autocorrelation(Gradients g, bool horizontal)
    {
        int length = horizontal ? g.W : g.H, lines = horizontal ? g.H : g.W;
        int n = 1; while (n < length * 2) n <<= 1;
        var power = new double[n];
        var re = new double[n]; var im = new double[n];
        int step = lines > 600 ? 2 : 1;
        // Two real lines per complex transform.
        for (int a = 1; a + step < lines - 1; a += 2 * step)
        {
            int b = a + step;
            Array.Clear(re); Array.Clear(im);
            for (int k = 1; k < length - 1; k++)
            {
                re[k] = HighPass(g, horizontal, a, k);
                im[k] = HighPass(g, horizontal, b, k);
            }
            Fft(re, im, false);
            for (int k = 0; k < n; k++)
            {
                int m = (n - k) & (n - 1);
                // Spectra of the two real lines from the combined transform.
                double ar = (re[k] + re[m]) / 2, ai = (im[k] - im[m]) / 2;
                double br = (im[k] + im[m]) / 2, bi = -(re[k] - re[m]) / 2;
                power[k] += ar * ar + ai * ai + br * br + bi * bi;
            }
        }
        Array.Clear(im);
        Fft(power, im, true);
        var ac = new double[length / 2];
        double zero = power[0] > 0 ? power[0] : 1;
        for (int k = 0; k < ac.Length; k++) ac[k] = power[k] / zero;
        return ac;
    }

    private static double HighPass(Gradients g, bool horizontal, int line, int k)
    {
        int x = horizontal ? k : line, y = horizontal ? line : k, w = g.W;
        if (x < 1 || y < 1 || x >= g.W - 1 || y >= g.H - 1) return 0;
        int i = y * w + x;
        return g.Luma[i] - (g.Luma[i - 1] + g.Luma[i + 1] + g.Luma[i - w] + g.Luma[i + w]) / 4;
    }

    private static void Fft(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int j = 0; j < len / 2; j++)
                {
                    int u = i + j, v = i + j + len / 2;
                    double tr = re[v] * cr - im[v] * ci, ti = re[v] * ci + im[v] * cr;
                    re[v] = re[u] - tr; im[v] = im[u] - ti;
                    re[u] += tr; im[u] += ti;
                    double next = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = next;
                }
            }
        }
    }

    // ---------------------------------------------------------------- 2. position

    /// <summary>
    /// What a tile looks like on screen: 4x4 colour samples inside it. Every tile with the same
    /// block looks the same once the grid sits right, whatever the block's shape (a small stone in
    /// dirt has no edge at the tile border, but its stone is always at the same place).
    /// </summary>
    private const int Samples = 4, Dims = Samples * Samples * 3;

    /// <summary>Map tiles as group numbers (-1: nothing drawn, the backdrop shows through).</summary>
    private sealed class Groups
    {
        public readonly int[] Of; public readonly int Count;
        public Groups(int[] keys)
        {
            Of = new int[keys.Length];
            var index = new Dictionary<int, int>();
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i] == 0) { Of[i] = -1; continue; }
                if (!index.TryGetValue(keys[i], out int g)) index[keys[i]] = g = index.Count;
                Of[i] = g;
            }
            Count = index.Count;
        }
    }

    /// <summary>
    /// How well an alignment explains the image: the share of the tiles' appearance that their block
    /// type accounts for (adjusted R squared, 0..1). <paramref name="stride"/> thins tiles for the wide search.
    /// </summary>
    private static double Consistency(Gradients g, Groups groups, int mw, int mh, double s, double ox, double oy, int stride, out int tiles)
    {
        tiles = 0;
        int t0 = Math.Max(0, (int)Math.Ceiling(-ox / s)), t1 = Math.Min(mw - 1, (int)Math.Floor((g.W - ox) / s) - 1);
        int r0 = Math.Max(0, (int)Math.Ceiling(-oy / s)), r1 = Math.Min(mh - 1, (int)Math.Floor((g.H - oy) / s) - 1);
        if (t1 < t0 || r1 < r0) return 0;
        var sums = new double[groups.Count * Dims]; var counts = new int[groups.Count];
        double squares = 0; var total = new double[Dims];
        var sample = new double[Dims];
        for (int r = r0; r <= r1; r += stride)
            for (int t = t0; t <= t1; t += stride)
            {
                int group = groups.Of[r * mw + t];
                if (group < 0) continue;
                double left = ox + t * s, top = oy + r * s;
                for (int i = 0; i < Samples; i++)
                {
                    int y = Math.Clamp((int)(top + (i + 0.5) * s / Samples), 0, g.H - 1);
                    for (int j = 0; j < Samples; j++)
                    {
                        int x = Math.Clamp((int)(left + (j + 0.5) * s / Samples), 0, g.W - 1);
                        int o = (y * g.W + x) * 4, d = (i * Samples + j) * 3;
                        sample[d] = g.Px[o]; sample[d + 1] = g.Px[o + 1]; sample[d + 2] = g.Px[o + 2];
                    }
                }
                // Only the pattern inside the tile counts, not its overall colour: a layered world
                // (sky, dirt, lava, bedrock bands) would otherwise reward any roughly right guess.
                for (int c = 0; c < 3; c++)
                {
                    double mean = 0;
                    for (int d = c; d < Dims; d += 3) mean += sample[d];
                    mean /= Samples * Samples;
                    for (int d = c; d < Dims; d += 3) sample[d] -= mean;
                }
                int at = group * Dims;
                for (int d = 0; d < Dims; d++) { double v = sample[d]; sums[at + d] += v; total[d] += v; squares += v * v; }
                counts[group]++; tiles++;
            }
        int used = 0; double explained = 0;
        for (int k = 0; k < groups.Count; k++)
        {
            if (counts[k] == 0) continue;
            used++;
            double norm = 0; int at = k * Dims;
            for (int d = 0; d < Dims; d++) norm += sums[at + d] * sums[at + d];
            explained += norm / counts[k];
        }
        if (tiles - used < 8 || tiles < 2) return 0;
        double totalNorm = 0; for (int d = 0; d < Dims; d++) totalNorm += total[d] * total[d];
        double ssTotal = squares - totalNorm / tiles, ssWithin = squares - explained;
        if (ssTotal <= 1e-9) return 0;
        return 1 - (ssWithin / (tiles - used)) / (ssTotal / (tiles - 1));
    }

    /// <summary>Strongest edge across a vertical boundary at screen x (+-1 px), at height y.</summary>
    private static float EdgeX(Gradients g, double x, int y)
    {
        int b = (int)Math.Round(x);
        if (b < 2 || b >= g.W - 2 || y < 0 || y >= g.H) return -1;
        int row = y * g.W;
        return Math.Max(g.Gx[row + b], Math.Max(g.Gx[row + b - 1], g.Gx[row + b + 1]));
    }

    private static float EdgeY(Gradients g, int x, double y)
    {
        int b = (int)Math.Round(y);
        if (b < 2 || b >= g.H - 2 || x < 0 || x >= g.W) return -1;
        return Math.Max(g.Gy[b * g.W + x], Math.Max(g.Gy[(b - 1) * g.W + x], g.Gy[(b + 1) * g.W + x]));
    }

    private static int Key(int[] keys, int w, int h, int x, int y) => x < 0 || y < 0 || x >= w || y >= h ? 0 : keys[y * w + x];

    /// <summary>
    /// Edge evidence for an alignment: mean edge strength where the map says two different things
    /// touch minus where it says they are the same, weighted by the square root of the edge count.
    /// Good for finding the right tile row/column; a block that does not fill its tile (a stone in
    /// dirt) can pull it by part of a tile, which the appearance check then corrects.
    /// </summary>
    private static double Edges(Gradients g, int[] keys, int mw, int mh, double s, double ox, double oy, int stride, out int edges)
    {
        double diff = 0, same = 0; int nd = 0, ns = 0;
        int t0 = Math.Max(0, (int)Math.Ceiling((2 - ox) / s)), t1 = Math.Min(mw, (int)Math.Floor((g.W - 3 - ox) / s));
        int r0 = Math.Max(-1, (int)Math.Floor(-oy / s)), r1 = Math.Min(mh, (int)Math.Ceiling((g.H - oy) / s));
        for (int t = t0; t <= t1; t += stride)
        {
            double x = ox + t * s;
            for (int r = r0; r <= r1; r += stride)
            {
                int a = Key(keys, mw, mh, t - 1, r), b = Key(keys, mw, mh, t, r);
                float e = EdgeX(g, x, (int)(oy + (r + 0.5) * s));
                if (e < 0) continue;
                if (a != b) { diff += e; nd++; } else { same += e; ns++; }
            }
        }
        int c0 = Math.Max(-1, (int)Math.Floor(-ox / s)), c1 = Math.Min(mw, (int)Math.Ceiling((g.W - ox) / s));
        int q0 = Math.Max(0, (int)Math.Ceiling((2 - oy) / s)), q1 = Math.Min(mh, (int)Math.Floor((g.H - 3 - oy) / s));
        for (int r = q0; r <= q1; r += stride)
        {
            double y = oy + r * s;
            for (int t = c0; t <= c1; t += stride)
            {
                int a = Key(keys, mw, mh, t, r - 1), b = Key(keys, mw, mh, t, r);
                float e = EdgeY(g, (int)(ox + (t + 0.5) * s), y);
                if (e < 0) continue;
                if (a != b) { diff += e; nd++; } else { same += e; ns++; }
            }
        }
        edges = nd;
        if (nd == 0) return 0;
        return (diff / nd - (ns > 0 ? same / ns : 0)) * Math.Sqrt(nd);
    }

    /// <summary>Strongest response of a set of evenly spaced boundaries (period s) in one axis: the grid phase.</summary>
    private static double Phase(Gradients g, double s, bool horizontal)
    {
        int length = horizontal ? g.W : g.H;
        var profile = new double[length];
        for (int y = 0; y < g.H; y += 2)
            for (int x = 0; x < g.W; x += horizontal ? 1 : 2)
                if (horizontal) profile[x] += g.Gx[y * g.W + x];
                else profile[y] += g.Gy[y * g.W + x];
        double best = 0, bestV = double.MinValue;
        for (double p = 0; p < s; p += 0.1)
        {
            double v = 0; int n = 0;
            for (double b = p; b < length - 1; b += s) { v += At(profile, b); n++; }
            if (n > 0 && v / n > bestV) { bestV = v / n; best = p; }
        }
        return best;
    }

    private static ScreenFit? Align(Gradients g, int[] keys, Groups groups, int mw, int mh, double s, double px, double py, out double second)
    {
        second = 0;
        double phx = Phase(g, s, true), phy = Phase(g, s, false);
        // 1. The tile row/column from edge evidence, over every grid origin that keeps the player on screen.
        int mx0 = (int)Math.Floor((-px * s - phx) / s) - 1, mx1 = (int)Math.Ceiling((g.W - px * s - phx) / s) + 1;
        int my0 = (int)Math.Floor((-py * s - phy) / s) - 1, my1 = (int)Math.Ceiling((g.H - py * s - phy) / s) + 1;
        long cells = (long)(g.W / s + 2) * (long)(g.H / s + 2) * 2;
        long candidates = (long)(mx1 - mx0 + 1) * (my1 - my0 + 1);
        int stride = 1;
        while (cells / (stride * stride) * candidates > 25_000_000 && stride < 16) stride++;
        var scored = new List<(double V, int Mx, int My)>();
        for (int mx = mx0; mx <= mx1; mx++)
            for (int my = my0; my <= my1; my++)
            {
                double v = Edges(g, keys, mw, mh, s, phx + mx * s, phy + my * s, stride, out int n);
                if (n >= 4) scored.Add((v, mx, my));
            }
        if (scored.Count == 0) return null;
        var top = scored.OrderByDescending(c => c.V).Take(stride > 1 ? 12 : 2).ToList();
        if (stride > 1)
            top = top.Select(c => (Edges(g, keys, mw, mh, s, phx + c.Mx * s, phy + c.My * s, 1, out _), c.Mx, c.My))
                .OrderByDescending(c => c.Item1).ToList();
        double ox = phx + top[0].Mx * s, oy = phy + top[0].My * s;

        // 2. Within the tile: slide the grid (+-0.6 tile per axis, then finer) to where tiles of the
        // same block look alike.
        double bv = Consistency(g, groups, mw, mh, s, ox, oy, 1, out _);
        foreach (double step in new[] { Math.Max(0.5, s / 16), 0.25, 0.1 })
        {
            double reach = step >= 0.5 ? 0.6 * s : step * 4;
            for (int round = 0; round < 2; round++)
            {
                double bx = ox, by = oy;
                for (double d = -reach; d <= reach; d += step)
                {
                    double v = Consistency(g, groups, mw, mh, s, ox + d, oy, 1, out int n);
                    if (n >= 12 && v > bv) { bv = v; bx = ox + d; }
                }
                ox = bx;
                for (double d = -reach; d <= reach; d += step)
                {
                    double v = Consistency(g, groups, mw, mh, s, ox, oy + d, 1, out int n);
                    if (n >= 12 && v > bv) { bv = v; by = oy + d; }
                }
                oy = by;
            }
        }
        // 3. A whole tile off still looks alike in a uniform area: the neighbours must look clearly worse.
        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            second = Math.Max(second, Consistency(g, groups, mw, mh, s, ox + dx * s, oy + dy * s, 1, out _));
        Consistency(g, groups, mw, mh, s, ox, oy, 1, out int tiles);
        double evidence = Edges(g, keys, mw, mh, s, ox, oy, 1, out _);
        return new ScreenFit(s, ox, oy, bv, evidence, tiles);
    }
}
