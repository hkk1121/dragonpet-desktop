using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

// 蓝色星原助手：小地图朝向和定位、扫图拼图、扫图时的输入守卫。和主程序的 uia.cs 一起编译（partial class Uia），可以直接用里面的截图、找窗口等方法
public static partial class Uia {
  const double MinimapCenterX = 0.075, MinimapCenterY = 0.114, MinimapRadius = 0.047;

  // 输入游戏客户区截图。识别成功时返回从正上方顺时针量起的角度 [0, 360)，失败时角度为 NaN。
  public static bool TryReadMinimapHeading(Bitmap screenshot, out double degrees) {
    degrees = double.NaN;
    if (screenshot == null) return false;
    double radius = screenshot.Width * MinimapRadius, crop = radius * 0.17;
    double cx = screenshot.Width * MinimapCenterX, cy = screenshot.Height * MinimapCenterY;
    if (cy < crop) return false;
    const int side = 65;
    var bounds = new RectangleF((float)(cx - crop), (float)(cy - crop), (float)(2 * crop), (float)(2 * crop));
    byte[] pixels = ReadMapPixels(screenshot, bounds, side, side);
    var orange = new double[side * side];
    for (int i = 0; i < orange.Length; i++) {
      int b = pixels[i * 3], g = pixels[i * 3 + 1], r = pixels[i * 3 + 2];
      double chroma = Math.Min(0.65 * (r - b), 3.0 * (r - g));
      orange[i] = Math.Max(0, Math.Min(1, (chroma - 18) / 53)) * Math.Max(0, Math.Min(1, (r - 155) / 70.0));
    }

    // 以小地图半径为单位构造带尖端和后缘的轮廓，软化边缘以兼容 JPEG 和低档渲染。
    const double sampleStep = 0.011;
    double gridScale = side / 0.34, middle = (side - 1) * 0.5;
    var offsets = new List<PointF>();
    var weights = new List<double>();
    double sumWeight = 0, sumWeight2 = 0;
    for (int y = -12; y <= 12; y++) for (int x = -12; x <= 12; x++) {
      if (x * x + y * y > 12 * 12) continue;
      double forward = y * sampleStep, lateral = Math.Abs(x * sampleStep);
      double halfWidth = forward > -0.041 ? (0.105 - forward) * 0.52 : (forward + 0.092) * 1.49;
      double weight = Math.Max(0, Math.Min(1, 0.5 + (halfWidth - lateral) / 0.025));
      offsets.Add(new PointF((float)(x * sampleStep * gridScale), (float)(forward * gridScale)));
      weights.Add(weight);
      sumWeight += weight;
      sumWeight2 += weight * weight;
    }
    var scores = new double[180];
    int count = offsets.Count;
    double templateEnergy = sumWeight2 - sumWeight * sumWeight / count;
    var rotated = new PointF[count];
    int best = 0;
    for (int a = 0; a < scores.Length; a++) {
      double angle = a * Math.PI / 90, sin = Math.Sin(angle), cos = Math.Cos(angle);
      for (int i = 0; i < count; i++) {
        PointF p = offsets[i];
        rotated[i] = new PointF((float)(p.X * cos + p.Y * sin), (float)(p.X * sin - p.Y * cos));
      }
      for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) {
        double ox = middle + dx * 0.015 * gridScale, oy = middle + dy * 0.015 * gridScale;
        double sum = 0, sum2 = 0, product = 0;
        for (int i = 0; i < count; i++) {
          double x = ox + rotated[i].X, y = oy + rotated[i].Y;
          int ix = (int)x, iy = (int)y, index = iy * side + ix;
          double fx = x - ix, fy = y - iy;
          double top = orange[index] * (1 - fx) + orange[index + 1] * fx;
          double bottom = orange[index + side] * (1 - fx) + orange[index + side + 1] * fx;
          double value = top * (1 - fy) + bottom * fy;
          sum += value;
          sum2 += value * value;
          product += value * weights[i];
        }
        double covariance = product - sum * sumWeight / count, energy = sum2 - sum * sum / count;
        if (product / sumWeight < 0.17 || energy <= 0 || covariance / templateEnergy < 0.14) continue;
        double score = covariance / Math.Sqrt(energy * templateEnergy) - 0.012 * (dx * dx + dy * dy);
        scores[a] = Math.Max(scores[a], score);
      }
      if (scores[a] > scores[best]) best = a;
    }
    if (scores[best] < 0.64) return false;
    for (int a = 0; a < scores.Length; a++) {
      int distance = Math.Abs(a - best);
      if (Math.Min(distance, scores.Length - distance) < 24 || scores[best] - scores[a] >= 0.024) continue;
      // 只比较分离的峰值，宽峰两侧的斜坡不算另一个方向。
      bool peak = true;
      for (int delta = -4; delta <= 4; delta++) {
        if (scores[(a + delta + scores.Length) % scores.Length] > scores[a]) { peak = false; break; }
      }
      if (peak) return false;
    }
    degrees = best * 2;
    return true;
  }

  struct TerrainSample {
    public int X, Y, Offset;
    public float Luma, RedGreen, GreenBlue;
  }

  // 地图北朝上。mapRadius 是小地图半径所覆盖的地形在大图上的像素数，与截图分辨率无关。
  // previous 为空时全图搜索，否则只在以它为圆心、searchRadii 个小地图半径内搜索。
  // 成功时 position 为大图像素坐标，失败时为 PointF.Empty。confidence 是 0~1 的匹配分。
  public static bool TryLocateMinimap(Bitmap screenshot, Bitmap worldMap, double mapRadius, PointF? previous,
      double searchRadii, out PointF position, out double confidence) {
    position = PointF.Empty;
    confidence = 0;
    if (screenshot == null || worldMap == null || !(mapRadius > 0 && mapRadius < Math.Max(worldMap.Width, worldMap.Height))) return false;
    if (previous.HasValue && (!(searchRadii > 0 && searchRadii < double.PositiveInfinity)
        || !(previous.Value.X >= 0 && previous.Value.X < worldMap.Width && previous.Value.Y >= 0 && previous.Value.Y < worldMap.Height))) return false;

    // 在统一的地形采样密度上搜索，跳过中心箭头、外圈图标和透明渐变。
    const int radius = 32, side = radius * 2 + 1, coarseStep = 4, tileSize = 12;
    double screenRadius = screenshot.Width * MinimapRadius, screenCrop = screenRadius * side / (2 * radius);
    double cx = screenshot.Width * MinimapCenterX, cy = screenshot.Height * MinimapCenterY;
    if (cy < screenCrop) return false;
    var screenBounds = new RectangleF((float)(cx - screenCrop), (float)(cy - screenCrop), (float)(2 * screenCrop), (float)(2 * screenCrop));
    byte[] query = ReadMapPixels(screenshot, screenBounds, side, side);

    double reach = previous.HasValue ? searchRadii * mapRadius : 0;
    double padding = mapRadius * 0.9;
    double left = previous.HasValue ? Math.Max(0, previous.Value.X - reach - padding) : 0;
    double top = previous.HasValue ? Math.Max(0, previous.Value.Y - reach - padding) : 0;
    double right = previous.HasValue ? Math.Min(worldMap.Width, previous.Value.X + reach + padding) : worldMap.Width;
    double bottom = previous.HasValue ? Math.Min(worldMap.Height, previous.Value.Y + reach + padding) : worldMap.Height;
    double step = mapRadius / radius;
    int width = (int)Math.Round((right - left) / step), height = (int)Math.Round((bottom - top) / step);
    if (width < 1 || height < 1) return false;
    var mapBounds = new RectangleF((float)left, (float)top, (float)(right - left), (float)(bottom - top));
    double stepX = (right - left) / width, stepY = (bottom - top) / height;
    double px = previous.HasValue ? (previous.Value.X - left) / stepX - 0.5 : 0;
    double py = previous.HasValue ? (previous.Value.Y - top) / stepY - 0.5 : 0;
    int startX = previous.HasValue ? Math.Max(0, (int)Math.Ceiling(px - reach / stepX)) : 0;
    int startY = previous.HasValue ? Math.Max(0, (int)Math.Ceiling(py - reach / stepY)) : 0;
    int endX = previous.HasValue ? Math.Min(width - 1, (int)Math.Floor(px + reach / stepX)) : width - 1;
    int endY = previous.HasValue ? Math.Min(height - 1, (int)Math.Floor(py + reach / stepY)) : height - 1;
    if (startX > endX || startY > endY) return false;

    // 大图按只读底图使用，换图时传入新的 Bitmap。附近搜索保留原来的局部采样网格。
    var entries = TerrainCache.GetValue(worldMap, key => new TerrainCacheEntry[2]);
    TerrainSample[] map;
    lock (entries) {
      int slot = previous.HasValue ? 1 : 0;
      var entry = entries[slot];
      if (entry == null || entry.Bounds != mapBounds || entry.Width != width || entry.Height != height) {
        byte[] pixels = ReadMapPixels(worldMap, mapBounds, width, height);
        map = new TerrainSample[width * height];
        for (int i = 0; i < map.Length; i++) {
          int b = pixels[i * 3], g = pixels[i * 3 + 1], r = pixels[i * 3 + 2];
          map[i].Luma = 0.12f * r + 0.26f * g + 0.10f * b;
          map[i].RedGreen = r - g;
          map[i].GreenBlue = g - b;
        }
        entries[slot] = new TerrainCacheEntry { Bounds = mapBounds, Width = width, Height = height, Map = map };
      } else map = entry.Map;
    }
    var coarse = new List<TerrainSample>();
    var fine = new List<TerrainSample>();
    for (int y = -radius; y <= radius; y += 2) for (int x = -radius; x <= radius; x += 2) {
      double d2 = (x * x + y * y) / (double)(radius * radius);
      if (d2 < 0.23 * 0.23 || d2 > 0.83 * 0.83) continue;
      int i = ((y + radius) * side + x + radius) * 3;
      int b = query[i], g = query[i + 1], r = query[i + 2];
      var sample = new TerrainSample { X = x, Y = y, Offset = y * width + x,
        Luma = 0.12f * r + 0.26f * g + 0.10f * b, RedGreen = r - g, GreenBlue = g - b };
      fine.Add(sample);
      if (x % coarseStep == 0 && y % coarseStep == 0) coarse.Add(sample);
    }
    TerrainSample[] coarseSamples = coarse.ToArray(), fineSamples = fine.ToArray();

    // 先在稀疏网格中找各区域的峰值，再逐像素细化，保留异地峰值用来拒绝重复地形。
    Func<int, int, bool> inRange = (x, y) => {
      if (!previous.HasValue) return true;
      double dx = (x - px) * stepX, dy = (y - py) * stepY;
      return dx * dx + dy * dy <= reach * reach;
    };
    var candidates = new List<KeyValuePair<Point, double>>();
    for (int ty = startY; ty <= endY; ty += tileSize) for (int tx = startX; tx <= endX; tx += tileSize) {
      double best = 0.20;
      Point at = Point.Empty;
      for (int y = ty; y <= endY && y < ty + tileSize; y += coarseStep) for (int x = tx; x <= endX && x < tx + tileSize; x += coarseStep) {
        if (!inRange(x, y)) continue;
        double score = ScoreTerrain(map, width, height, x, y, coarseSamples, false);
        if (score > best) { best = score; at = new Point(x, y); }
      }
      if (best > 0.20) candidates.Add(new KeyValuePair<Point, double>(at, best));
    }
    candidates.Sort((a, b) => b.Value.CompareTo(a.Value));
    var peaks = new List<KeyValuePair<Point, double>>();
    for (int i = 0; i < candidates.Count && i < 32; i++) {
      Point at = candidates[i].Key, refined = at;
      double best = -1;
      for (int y = Math.Max(startY, at.Y - coarseStep); y <= Math.Min(endY, at.Y + coarseStep); y++) {
        for (int x = Math.Max(startX, at.X - coarseStep); x <= Math.Min(endX, at.X + coarseStep); x++) {
          if (!inRange(x, y)) continue;
          double score = ScoreTerrain(map, width, height, x, y, fineSamples, true);
          if (score > best) { best = score; refined = new Point(x, y); }
        }
      }
      peaks.Add(new KeyValuePair<Point, double>(refined, best));
    }
    if (peaks.Count == 0) return false;
    peaks.Sort((a, b) => b.Value.CompareTo(a.Value));
    Point found = peaks[0].Key;
    double bestScore = peaks[0].Value, runnerUp = 0;
    double separated = radius * 0.34;
    foreach (var peak in peaks) {
      int dx = peak.Key.X - found.X, dy = peak.Key.Y - found.Y;
      if (dx * dx + dy * dy >= separated * separated) { runnerUp = peak.Value; break; }
    }
    confidence = Math.Max(0, Math.Min(1, bestScore)) * Math.Min(1, Math.Max(0, bestScore - runnerUp) / 0.10);
    if (bestScore < 0.64 || confidence < 0.50) return false;
    position = new PointF((float)(left + (found.X + 0.5) * stepX), (float)(top + (found.Y + 0.5) * stepY));
    return true;
  }

  // 亮度和两个色差一起做零均值归一化相关。部分出界时仅比较重叠区，并扣减覆盖不足的分数。
  static double ScoreTerrain(TerrainSample[] map, int width, int height, int x, int y, TerrainSample[] samples, bool robust) {
    double al = 0, ar = 0, ag = 0, bl = 0, br = 0, bg = 0, aa = 0, bb = 0, ab = 0;
    int count = 0, center = y * width + x;
    for (int i = 0; i < samples.Length; i++) {
      TerrainSample a = samples[i];
      if ((uint)(x + a.X) >= (uint)width || (uint)(y + a.Y) >= (uint)height) continue;
      TerrainSample b = map[center + a.Offset];
      al += a.Luma; ar += a.RedGreen; ag += a.GreenBlue;
      bl += b.Luma; br += b.RedGreen; bg += b.GreenBlue;
      aa += a.Luma * a.Luma + a.RedGreen * a.RedGreen + a.GreenBlue * a.GreenBlue;
      bb += b.Luma * b.Luma + b.RedGreen * b.RedGreen + b.GreenBlue * b.GreenBlue;
      ab += a.Luma * b.Luma + a.RedGreen * b.RedGreen + a.GreenBlue * b.GreenBlue;
      count++;
    }
    double coverage = count / (double)samples.Length;
    if (coverage < 0.54) return -1;
    aa -= (al * al + ar * ar + ag * ag) / count;
    bb -= (bl * bl + br * br + bg * bg) / count;
    if (aa < 12 * count || bb < 12 * count) return -1;
    ab -= (al * bl + ar * br + ag * bg) / count;
    double plain = ab / Math.Sqrt(aa * bb) - 0.17 * (1 - coverage);
    if (!robust) return plain;
    // 第二遍：两边各自标准化后差得特别大的样本（小地图和大图上的图标、地名、视野扇形）不参与，丢掉多少比例就扣多少分
    double ma = al / count, mr = ar / count, mg = ag / count, na = bl / count, nr = br / count, ng = bg / count;
    double sa = Math.Sqrt(aa / count), sb = Math.Sqrt(bb / count);
    double kal = 0, kar = 0, kag = 0, kbl = 0, kbr = 0, kbg = 0, kaa = 0, kbb = 0, kab = 0;
    int kept = 0;
    for (int i = 0; i < samples.Length; i++) {
      TerrainSample a = samples[i];
      if ((uint)(x + a.X) >= (uint)width || (uint)(y + a.Y) >= (uint)height) continue;
      TerrainSample b = map[center + a.Offset];
      double dl = (a.Luma - ma) / sa - (b.Luma - na) / sb, dr = (a.RedGreen - mr) / sa - (b.RedGreen - nr) / sb,
        dg = (a.GreenBlue - mg) / sa - (b.GreenBlue - ng) / sb;
      if (dl * dl + dr * dr + dg * dg > 1.5) continue;
      kal += a.Luma; kar += a.RedGreen; kag += a.GreenBlue;
      kbl += b.Luma; kbr += b.RedGreen; kbg += b.GreenBlue;
      kaa += a.Luma * a.Luma + a.RedGreen * a.RedGreen + a.GreenBlue * a.GreenBlue;
      kbb += b.Luma * b.Luma + b.RedGreen * b.RedGreen + b.GreenBlue * b.GreenBlue;
      kab += a.Luma * b.Luma + a.RedGreen * b.RedGreen + a.GreenBlue * b.GreenBlue;
      kept++;
    }
    if (kept < count / 2) return plain;
    kaa -= (kal * kal + kar * kar + kag * kag) / kept;
    kbb -= (kbl * kbl + kbr * kbr + kbg * kbg) / kept;
    if (kaa < 12 * kept || kbb < 12 * kept) return plain;
    kab -= (kal * kbl + kar * kbr + kag * kbg) / kept;
    return Math.Max(plain, kab / Math.Sqrt(kaa * kbb) - 0.17 * (1 - coverage) - (count - kept) / (double)count);
  }

  static byte[] ReadMapPixels(Bitmap source, RectangleF bounds, int width, int height) {
    using (var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb)) {
      using (Graphics g = Graphics.FromImage(bitmap)) {
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(source, new RectangleF(0, 0, width, height), bounds, GraphicsUnit.Pixel);
      }
      int row = width * 3;
      var pixels = new byte[row * height];
      var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
      try {
        for (int y = 0; y < height; y++) Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * row, row);
      } finally {
        bitmap.UnlockBits(data);
      }
      return pixels;
    }
  }

  sealed class TerrainCacheEntry {
    public RectangleF Bounds;
    public int Width, Height;
    public TerrainSample[] Map;
  }
  static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, TerrainCacheEntry[]> TerrainCache =
    new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, TerrainCacheEntry[]>();

  // 在给定的像素半径序列中全图定位，返回成功候选中置信度最高的一组。失败时半径和分数为零。
  public static bool TryMeasureMinimapRadius(Bitmap screenshot, Bitmap worldMap, double minRadius, double maxRadius,
      double increment, out double mapRadius, out PointF position, out double confidence) {
    mapRadius = confidence = 0;
    position = PointF.Empty;
    if (screenshot == null || worldMap == null || !(minRadius > 0 && maxRadius >= minRadius &&
        maxRadius < Math.Max(worldMap.Width, worldMap.Height) && increment > 0 && !double.IsInfinity(increment))) return false;
    for (double r = minRadius; r <= maxRadius; r += increment) {
      PointF point;
      double score;
      if (TryLocateMinimap(screenshot, worldMap, r, null, 0, out point, out score) && score > confidence) {
        mapRadius = r;
        position = point;
        confidence = score;
      }
      if (r + increment <= r) break;
    }
    return mapRadius > 0;
  }

  sealed class ScanTile {
    public string Path;
    public int Row, Col, Area;
    public Point? Origin;
    public byte[] Thumb;
    public bool[] Mask;
    public List<Point> Anchors = new List<Point>();
  }

  sealed class ScanEdge {
    public ScanTile A, B;
    public Point Delta;
    public int Votes;
  }

  // 文件名 r行-c列 表示从左到右、从上到下的相邻关系。返回每张原始截图左上角在 PNG 中的坐标。
  // 无法接入主地形的截图不出现在返回表中。无地形、尺寸不符或完全对不上时抛出异常。
  public static Dictionary<string, Point> StitchMapScreenshots(string directory, string outputPng,
      string overviewPath = null, double overviewScale = 0, string detailPath = null) {
    var tiles = new Dictionary<Point, ScanTile>();
    int width = 0, height = 0, tw = 0, th = 0;
    var names = new System.Text.RegularExpressions.Regex(@"^r(\d+)-c(\d+)\.(jpg|jpeg|png)$",
      System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    var paths = new List<string>(System.IO.Directory.GetFiles(directory));
    paths.Sort(StringComparer.OrdinalIgnoreCase);
    if (detailPath != null) paths.Add(detailPath);
    foreach (string path in paths) {
      var match = names.Match(System.IO.Path.GetFileName(path));
      bool detail = path == detailPath;
      if (!match.Success && !detail) continue;
      var tile = new ScanTile { Path = path, Row = detail ? -2 : int.Parse(match.Groups[1].Value), Col = detail ? -2 : int.Parse(match.Groups[2].Value) };
      using (var frame = new Bitmap(path)) {
        if (tiles.Count == 0) {
          width = frame.Width; height = frame.Height;
          double divisor = Math.Max(1, width / 440.0);
          tw = (int)Math.Round(width / divisor); th = (int)Math.Round(height / divisor);
        }
        if (width != frame.Width || height != frame.Height || tw < 64 || th < 48)
          throw new ArgumentException("截图尺寸不一致或太小：" + path);
        tile.Thumb = ReadMapPixels(frame, new Rectangle(0, 0, width, height), tw, th);
      }
      // 每格选一个既有地形颜色又有纹理的点，跳过黑雾底纹与细金线。
      int grid = Math.Max(10, tw / 18);
      for (int gy = th / 9; gy < th * .87; gy += grid) for (int gx = tw / 16; gx < tw * .93; gx += grid) {
        Point best = Point.Empty;
        int bestContrast = 0;
        for (int y = gy; y < Math.Min(gy + grid, th * .87); y += 2) for (int x = gx; x < Math.Min(gx + grid, tw * .93); x += 2) {
          if (y < 6 || y >= th - 6 || x < 6 || x >= tw - 6 || (y > th * .74 && (x < tw * .12 || x > tw * .84))) continue;
          int i = (y * tw + x) * 3;
          byte[] p = tile.Thumb;
          if (p[i+1] < 48 || p[i+1] < p[i+2] * .81) continue;
          tile.Area++;
          int contrast = 0;
          foreach (int offset in ScanDirections) {
            int j = i + (Math.Abs(offset) == 1 ? offset : Math.Sign(offset) * tw) * 12;
            contrast += Math.Abs(p[i+1] - p[j+1]) + Math.Abs(p[i] - p[j]);
          }
          if (contrast > bestContrast) { bestContrast = contrast; best = new Point(x, y); }
        }
        if (bestContrast >= 45) tile.Anchors.Add(best);
      }
      tiles.Add(new Point(tile.Col, tile.Row), tile);
    }
    var edges = new List<ScanEdge>();
    foreach (ScanTile a in tiles.Values) for (int axis = 0; axis < 2; axis++) {
      ScanTile b;
      if (!tiles.TryGetValue(new Point(a.Col + (axis == 0 ? 1 : 0), a.Row + axis), out b)) continue;
      var edge = MatchScanPair(a, b, axis == 0, width, height, tw, th);
      if (edge != null) edges.Add(edge);
    }
    // 从地形最丰富的一张开始，每次沿独立地形块支持最多的边扩展。
    edges.Sort((a, b) => b.Votes.CompareTo(a.Votes));
    using (var overview = overviewPath == null ? null : new Bitmap(overviewPath)) {
      if (overview != null && !(overviewScale > 0 && overviewScale <= 1)) throw new ArgumentException("需提供缩小总图与扫描图的大致像素比例。");
      var pending = new List<ScanTile>(tiles.Values);
      pending.Sort((a,b) => b.Area.CompareTo(a.Area));
      bool first = true;
      while (pending.Count > 0) {
        ScanTile anchor = pending[0];
        pending.RemoveAt(0);
        if (anchor.Origin.HasValue || anchor.Anchors.Count < 3) continue;
        if (overview == null && tiles.Count > 1 && !edges.Exists(e => e.A == anchor || e.B == anchor)) continue;
        Point origin = Point.Empty;
        if (overview != null) {
          using (var frame = new Bitmap(anchor.Path)) {
            double fitted; PointF offset;
            if (!TryRegisterMapView(frame, overview, overviewScale, out fitted, out offset)) continue;
            if (first) overviewScale = fitted;
            else if (Math.Abs(fitted / overviewScale - 1) > .018) continue;
            origin = new Point((int)Math.Round((offset.X + width*.5*(fitted-overviewScale))/overviewScale),
              (int)Math.Round((offset.Y + height*.5*(fitted-overviewScale))/overviewScale));
          }
        }
        anchor.Origin = origin;
        first = false;
        for (;;) {
          ScanEdge next = edges.Find(e => e.A.Origin.HasValue != e.B.Origin.HasValue);
          if (next == null) break;
          if (next.A.Origin.HasValue) next.B.Origin = next.A.Origin.Value + (Size)next.Delta;
          else next.A.Origin = next.B.Origin.Value - (Size)next.Delta;
        }
        if (overview == null) break;
      }
      if (first) throw new InvalidOperationException("没有可核对的重叠地形。");
    }
    var used = new List<ScanTile>();
    var bounds = Rectangle.Empty;
    // 只复制安全内框，左右下角另行避开固定按钮和云纹。
    Rectangle crop = Rectangle.FromLTRB((int)Math.Ceiling(width * .055), (int)Math.Ceiling(height * .10),
      (int)(width * .936), (int)(height * .89));
    // 在缩图上以一小块连续的地形颜色为种子，向外留少量边沿。黑雾中的固定星盘不会被拼入。
    int cell = Math.Max(2, tw / 200), cols = (tw + cell - 1) / cell;
    foreach (ScanTile t in tiles.Values) if (t.Origin.HasValue) {
      used.Add(t);
      t.Mask = ScanTerrainMask(t.Thumb, tw, th, cell);
      // 画布只包住实际会复制的地形，没有地形的黑雾不留位置。
      int minCol = cols, maxCol = -1, minRow = t.Mask.Length / cols, maxRow = -1;
      for (int i = 0; i < t.Mask.Length; i++) {
        if (!t.Mask[i]) continue;
        minCol = Math.Min(minCol, i % cols); maxCol = Math.Max(maxCol, i % cols);
        minRow = Math.Min(minRow, i / cols); maxRow = Math.Max(maxRow, i / cols);
      }
      if (maxCol < 0) continue;
      Rectangle r = Rectangle.Intersect(crop, Rectangle.FromLTRB((int)Math.Floor(minCol * cell * (double)width / tw), (int)Math.Floor(minRow * cell * (double)height / th),
        (int)Math.Ceiling((maxCol + 1) * cell * (double)width / tw) + 1, (int)Math.Ceiling((maxRow + 1) * cell * (double)height / th) + 1));
      if (r.IsEmpty) continue;
      r.Offset(t.Origin.Value);
      bounds = bounds.IsEmpty ? r : Rectangle.Union(bounds, r);
    }
    if (used.Count == 1 && tiles.Count > 1) throw new InvalidOperationException("相邻截图缺少可核对的重叠地形。");
    int block = 0, cw = 0, ch = 0;
    bool[] safe = null, lowMask = null;
    if (overviewPath != null) {
      // 缩小档只有判定为地形的块会画上去，画布也只给这些块留位置。
      using (var view = new Bitmap(overviewPath)) {
        block = Math.Max(4, view.Width/240);
        cw = (view.Width+block-1)/block; ch = (view.Height+block-1)/block;
        byte[] low = ReadMapPixels(view, new Rectangle(0,0,cw*block,ch*block),cw,ch);
        safe = new bool[cw*ch];
        for (int y=0; y<ch; y++) for (int x=0; x<cw; x++) {
          double u=x*block/(double)view.Width, v=y*block/(double)view.Height;
          safe[y*cw+x] = u>=.009 && u<=.935 && v>=.018 && v<=.963 &&
            !(v<.082 && (u<.14 || (u>.438 && u<.562))) &&
            !(v>.74 && (u<.105 || u>.82)) && !(v>.89 && u>.36 && u<.64) && !(v>.934 && u>.71);
          if (!safe[y*cw+x]) Array.Clear(low,(y*cw+x)*3,3);
        }
        lowMask = ScanTerrainMask(low, cw, ch, 1);
        for (int y = 0; y < ch; y++) for (int x = 0; x < cw; x++) {
          if (!safe[y*cw+x] || !lowMask[y*cw+x]) continue;
          var rect = Rectangle.FromLTRB((int)Math.Round(x*block/overviewScale),(int)Math.Round(y*block/overviewScale),
            (int)Math.Round((x+1)*block/overviewScale),(int)Math.Round((y+1)*block/overviewScale));
          bounds = bounds.IsEmpty ? rect : Rectangle.Union(bounds, rect);
        }
      }
    }
    if (bounds.IsEmpty) throw new InvalidOperationException("截图里没有可拼入的地形。");
    var positions = new Dictionary<string, Point>();
    using (var canvas = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb)) {
      // 扫描断带时可用同一游戏的缩小档作为底层。沿用安全内框，只在确有地形的块内插值。
      if (overviewPath != null) using (var overview = new Bitmap(overviewPath)) using (Graphics g = Graphics.FromImage(canvas)) {
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        int ow = overview.Width, oh = overview.Height;
        using (var visible = new Region()) {
          visible.MakeEmpty();
          for (int y = 0; y < ch; y++) for (int x = 0; x < cw; x++) {
            if (!safe[y*cw+x] || !lowMask[y*cw+x]) continue;
            int x0 = (int)Math.Round(x*block/overviewScale)-bounds.X, y0 = (int)Math.Round(y*block/overviewScale)-bounds.Y;
            visible.Union(Rectangle.FromLTRB(x0,y0,(int)Math.Round((x+1)*block/overviewScale)-bounds.X,
              (int)Math.Round((y+1)*block/overviewScale)-bounds.Y));
          }
          g.SetClip(visible,CombineMode.Replace);
          g.DrawImage(overview,new RectangleF(-bounds.X,-bounds.Y,(float)(ow/overviewScale),(float)(oh/overviewScale)),new Rectangle(0,0,ow,oh),GraphicsUnit.Pixel);
        }
      }
      var pixels = canvas.LockBits(new Rectangle(Point.Empty, canvas.Size), ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
      try {
        foreach (ScanTile t in used) {
          var origin = new Point(t.Origin.Value.X - bounds.X, t.Origin.Value.Y - bounds.Y);
          positions.Add(System.IO.Path.GetFileName(t.Path), origin);
          bool[] mask = t.Mask;
          using (var frame = new Bitmap(t.Path)) {
            var data = frame.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try {
              var line = new byte[crop.Width * 3];
              for (int y = crop.Top; y < crop.Bottom; y++) {
                int start = y > height * .74 ? Math.Max(crop.Left, (int)(width * .105)) : crop.Left;
                int end = y > height * .79 ? Math.Min(crop.Right, (int)(width * .845)) : crop.Right;
                Marshal.Copy(IntPtr.Add(data.Scan0, (y-crop.Top)*data.Stride), line, 0, line.Length);
                int maskRow = (int)((long)y * th / height) / cell * cols;
                for (int x = start; x < end;) {
                  int col = (int)((long)x * tw / width) / cell;
                  int right = Math.Min(end, (int)Math.Ceiling((col + 1) * cell * (double)width / tw));
                  if (mask[maskRow + col])
                    Marshal.Copy(line, (x-crop.Left)*3, IntPtr.Add(pixels.Scan0, (origin.Y+y)*pixels.Stride+(origin.X+x)*3), (right-x)*3);
                  x = right;
                }
              }
            } finally { frame.UnlockBits(data); }
          }
        }
      } finally { canvas.UnlockBits(pixels); }
      canvas.Save(outputPng, ImageFormat.Png);
    }
    return positions;
  }

  static readonly int[] ScanDirections = { -1, 1, -2, 2 };

  // 缩图上的独立色块先投票找平移，再在原图的小块中逐像素细化。
  static ScanEdge MatchScanPair(ScanTile a, ScanTile b, bool horizontal, int w, int h, int tw, int th) {
    var matches = new List<KeyValuePair<Point, Point>>();
    byte[] pa = a.Thumb, pb = b.Thumb;
    foreach (Point p in b.Anchors) {
      int left = Math.Max(6, p.X - (horizontal ? tw/30 : tw/6));
      int right = Math.Min(tw-7, horizontal ? tw-7 : p.X+tw/6);
      int top = Math.Max(6, p.Y - (horizontal ? th/6 : th/30));
      int bottom = Math.Min(th-7, horizontal ? p.Y+th/6 : th-7);
      int best = 25*3*13, q = (p.Y*tw+p.X)*3;
      Point found = Point.Empty;
      for (int y = top; y <= bottom; y++) for (int x = left; x <= right; x++) {
        int at = (y*tw+x)*3;
        if (Math.Abs(pa[at+1]-pb[q+1]) > 30) continue;
        int cost = 0;
        for (int v = -6; v <= 6 && cost < best; v += 3) for (int u = -6; u <= 6; u += 3) {
          int d = (v*tw+u)*3;
          cost += Math.Abs(pa[at+d]-pb[q+d]) + Math.Abs(pa[at+d+1]-pb[q+d+1]) + Math.Abs(pa[at+d+2]-pb[q+d+2]);
        }
        if (cost < best) { best = cost; found = new Point(x-p.X, y-p.Y); }
      }
      // 完全重合要由大片真实地形证明，重复的屏幕底纹本身不能证明拖动撞边。
      if (Math.Abs(found.X) <= 2 && Math.Abs(found.Y) <= 2) {
        if (Math.Min(a.Area, b.Area) < tw * th * .012) continue;
        int same = 0, count = 0;
        for (int v = th/8; v < th*7/8; v += 7) for (int u = tw/12; u < tw*11/12; u += 7) {
          int j = (v*tw+u)*3;
          if (Math.Max(pa[j+1],pb[j+1]) < 60) continue;
          count++;
          if (Math.Abs(pa[j]-pb[j])+Math.Abs(pa[j+1]-pb[j+1])+Math.Abs(pa[j+2]-pb[j+2]) < 24) same++;
        }
        if (count == 0 || same < count*.9) continue;
      }
      if (best < 25*3*9) matches.Add(new KeyValuePair<Point, Point>(p, found));
    }
    var inliers = new List<KeyValuePair<Point, Point>>();
    foreach (var candidate in matches) {
      var group = matches.FindAll(m => Math.Abs(m.Value.X-candidate.Value.X) <= 2 && Math.Abs(m.Value.Y-candidate.Value.Y) <= 2);
      if (group.Count > inliers.Count) inliers = group;
    }
    if (inliers.Count < 3) return null;
    var xs = new List<int>(); var ys = new List<int>();
    // 多个取样点各自独立量原图位移，中位数抵抗图标遮挡和拖动时的云层动画。
    using (var fa = new Bitmap(a.Path)) using (var fb = new Bitmap(b.Path)) {
      for (int n = 0; n < Math.Min(12, inliers.Count); n++) {
        var m = inliers[n * inliers.Count / Math.Min(12, inliers.Count)];
        int x = (int)((m.Key.X+.5)*w/tw), y = (int)((m.Key.Y+.5)*h/th);
        int dx = (int)Math.Round(m.Value.X*(double)w/tw), dy = (int)Math.Round(m.Value.Y*(double)h/th);
        int span = Math.Max(3, (int)Math.Ceiling(2.5*w/tw)), rad = span*2;
        var rb = Rectangle.FromLTRB(x-rad,y-rad,x+rad+1,y+rad+1);
        var ra = rb; ra.Offset(dx,dy); ra.Inflate(span,span);
        var frame = new Rectangle(0,0,w,h);
        if (!frame.Contains(ra) || !frame.Contains(rb)) continue;
        byte[] ba = ReadMapPixels(fa,ra,ra.Width,ra.Height), bb = ReadMapPixels(fb,rb,rb.Width,rb.Height);
        int best = int.MaxValue, bx = 0, by = 0;
        for (int v = 0; v <= 2*span; v++) for (int u = 0; u <= 2*span; u++) {
          int cost = 0, stride = Math.Max(1, rad/10);
          for (int j = 0; j < rb.Height && cost < best; j += stride) for (int i = 0; i < rb.Width; i += stride) {
            int ia = ((v+j)*ra.Width+u+i)*3, ib = (j*rb.Width+i)*3;
            cost += Math.Min(80, Math.Abs(ba[ia]-bb[ib])+Math.Abs(ba[ia+1]-bb[ib+1])+Math.Abs(ba[ia+2]-bb[ib+2]));
          }
          if (cost < best) { best = cost; bx = dx+u-span; by = dy+v-span; }
        }
        xs.Add(bx); ys.Add(by);
      }
    }
    if (xs.Count < 3) return null;
    var offsets = new List<Point>();
    for (int i = 0; i < xs.Count; i++) offsets.Add(new Point(xs[i],ys[i]));
    xs.Sort(); ys.Sort();
    var delta = new Point(xs[xs.Count/2],ys[ys.Count/2]);
    int support = offsets.FindAll(p => Math.Abs(p.X-delta.X) <= 2 && Math.Abs(p.Y-delta.Y) <= 2).Count;
    return support >= 3 && support*2 >= xs.Count ? new ScanEdge { A = a, B = b, Delta = delta, Votes = inliers.Count*support/xs.Count } : null;
  }

  // 两张北朝上的同区域地图按 target = scale * source + offset 换算。approximateScale 是粗估值。
  public static bool TryRegisterMapView(Bitmap source, Bitmap target, double approximateScale, out double scale, out PointF offset) {
    scale = 0;
    offset = PointF.Empty;
    if (source == null || target == null || !(approximateScale > 0 && approximateScale < double.PositiveInfinity)) return false;
    double r = Math.Min(source.Width*.077, source.Height*.14);
    var pairs = new List<KeyValuePair<PointF, PointF>>();
    using (var query = new Bitmap(1280,720)) using (Graphics g = Graphics.FromImage(query)) {
      g.InterpolationMode = InterpolationMode.HighQualityBilinear;
      g.PixelOffsetMode = PixelOffsetMode.Half;
      double qr = query.Width * MinimapRadius;
      var dest = new RectangleF((float)(query.Width*MinimapCenterX-qr),(float)(query.Height*MinimapCenterY-qr),(float)(2*qr),(float)(2*qr));
      for (int y = 0; y < 4; y++) for (int x = 0; x < 6; x++) {
        var p = new PointF((float)(source.Width*(.095+.16*x)),(float)(source.Height*(.15+.23*y)));
        var block = new RectangleF((float)(p.X-r),(float)(p.Y-r),(float)(2*r),(float)(2*r));
        byte[] thumb = ReadMapPixels(source, block, 10, 10);
        int terrain = 0;
        for (int k = 0; k < thumb.Length; k+=3) if (thumb[k+1] > 47) terrain++;
        if (terrain < 55) continue;
        g.DrawImage(source, dest, block, GraphicsUnit.Pixel);
        PointF q; double score;
        if (TryLocateMinimap(query,target,r*approximateScale,null,0,out q,out score) && score >= .72)
          pairs.Add(new KeyValuePair<PointF,PointF>(p,q));
      }
    }
    // 两点给出假设，其余分散的地形块投票，再用内点拟合一个等比缩放和二维平移。
    var best = new List<KeyValuePair<PointF,PointF>>();
    double tolerance = Math.Max(2.2,r*approximateScale*.045);
    for (int i=0; i<pairs.Count; i++) for (int j=0; j<i; j++) {
      PointF p=pairs[i].Key, q=pairs[i].Value;
      double dx=p.X-pairs[j].Key.X, dy=p.Y-pairs[j].Key.Y, length=dx*dx+dy*dy;
      if (length < r*r*2) continue;
      double s=((q.X-pairs[j].Value.X)*dx+(q.Y-pairs[j].Value.Y)*dy)/length;
      if (Math.Abs(s/approximateScale-1) > .16) continue;
      var group=pairs.FindAll(m => Math.Abs((m.Key.X-p.X)*s+q.X-m.Value.X) < tolerance &&
        Math.Abs((m.Key.Y-p.Y)*s+q.Y-m.Value.Y) < tolerance);
      if (group.Count > best.Count) best=group;
    }
    if (best.Count < 3) return false;
    double px=0,py=0,qx=0,qy=0,dot=0,length2=0;
    foreach (var m in best) { px+=m.Key.X; py+=m.Key.Y; qx+=m.Value.X; qy+=m.Value.Y; }
    px/=best.Count; py/=best.Count; qx/=best.Count; qy/=best.Count;
    foreach (var m in best) {
      double dx=m.Key.X-px,dy=m.Key.Y-py;
      dot+=dx*(m.Value.X-qx)+dy*(m.Value.Y-qy);
      length2+=dx*dx+dy*dy;
    }
    scale=dot/length2;
    offset=new PointF((float)(qx-scale*px),(float)(qy-scale*py));
    return true;
  }

  // 不是黑雾底色就算地形，不限色相。细金线、星盘、孤立的图标和边框太窄，只认周围五格见方都是地形的核心格，核心必须连成一大片；核心向外还原一圈，保住地形的原有形状。
  static bool[] ScanTerrainMask(byte[] rgb, int width, int height, int cell) {
    int cols = (width+cell-1)/cell, rows = (height+cell-1)/cell;
    var seeds = new bool[rows*cols];
    var color = new bool[seeds.Length];
    var visible = new bool[seeds.Length];
    for (int y=0; y<rows; y++) for (int x=0; x<cols; x++) {
      int land=0, colored=0, samples=0;
      for (int j=Math.Max(0,y*cell-1); j<Math.Min(height,(y+1)*cell+1); j++)
        for (int i=Math.Max(0,x*cell-1); i<Math.Min(width,(x+1)*cell+1); i++) {
          int k=(j*width+i)*3, g=rgb[k+1], r=rgb[k+2], b=rgb[k];
          if (g>39) land++;
          if (g>43 && (g>r+5 || b>r+12 || Math.Max(r,Math.Max(g,b))-Math.Min(r,Math.Min(g,b))>=80)) colored++;
          samples++;
        }
      seeds[y*cols+x] = land >= samples*.61;
      color[y*cols+x] = colored >= samples*.42;
    }
    var core = new bool[seeds.Length];
    for (int y=0; y<rows; y++) for (int x=0; x<cols; x++) {
      bool inside = seeds[y*cols+x];
      for (int v=Math.Max(0,y-2); inside && v<=Math.Min(rows-1,y+2); v++) for (int u=Math.Max(0,x-2); u<=Math.Min(cols-1,x+2); u++) if (!seeds[v*cols+u]) { inside=false; break; }
      core[y*cols+x] = inside;
    }
    seeds = core;
    var group = new List<int>();
    for (int start=0; start<seeds.Length; start++) {
      if (!seeds[start]) continue;
      group.Clear();
      group.Add(start);
      seeds[start]=false;
      int colored=0;
      for (int k=0; k<group.Count; k++) {
        int i=group[k], x=i%cols, y=i/cols;
        if (color[i]) colored++;
        for (int v=Math.Max(0,y-1); v<=Math.Min(rows-1,y+1); v++) for (int u=Math.Max(0,x-1); u<=Math.Min(cols-1,x+1); u++) {
          int n=v*cols+u;
          if (seeds[n]) { seeds[n]=false; group.Add(n); }
        }
      }
      if (group.Count < Math.Max(12,seeds.Length/450) || colored < Math.Max(4,seeds.Length/3000)) continue;
      foreach (int i in group) {
        int x=i%cols, y=i/cols;
        for (int v=Math.Max(0,y-2); v<=Math.Min(rows-1,y+2); v++) for (int u=Math.Max(0,x-2); u<=Math.Min(cols-1,x+2); u++) visible[v*cols+u]=true;
      }
    }
    return visible;
  }

  // 只监听是否发生了真实输入，不读取按键内容。用独立消息循环，截图、OCR 或拼图时也能记住中断。
  public sealed class RoadInputGuard : IDisposable {
    delegate IntPtr Hook(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError=true)] static extern IntPtr SetWindowsHookEx(int type, Hook callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    readonly ManualResetEvent ready = new ManualResetEvent(false);
    readonly ManualResetEvent finish = new ManualResetEvent(false);
    readonly Thread watcher;
    readonly long window;
    readonly int owner;
    readonly string flag;
    volatile string reason;

    public RoadInputGuard(long hwnd, int process, string stopFile, int parent) {
      Init();
      window = hwnd; owner = process; flag = stopFile;
      watcher = new Thread(delegate() {
        Hook mouse = (code, msg, data) => {
          if (code >= 0 && (Marshal.ReadInt32(data, 12) & 1) == 0) reason = "检测到鼠标操作";
          return CallNextHookEx(IntPtr.Zero, code, msg, data);
        };
        Hook keyboard = (code, msg, data) => {
          if (code >= 0 && (Marshal.ReadInt32(data, 8) & 16) == 0) reason = "检测到键盘操作";
          return CallNextHookEx(IntPtr.Zero, code, msg, data);
        };
        IntPtr mh = IntPtr.Zero, kh = IntPtr.Zero;
        try {
          using (var desktop = Process.GetProcessById(parent)) {
            IntPtr module = GetModuleHandle(null);
            mh = SetWindowsHookEx(14, mouse, module, 0);
            kh = SetWindowsHookEx(13, keyboard, module, 0);
            if (mh == IntPtr.Zero || kh == IntPtr.Zero) throw new InvalidOperationException("无法监听用户接管");
            ready.Set();
            var away = new Stopwatch();
            do {
              Application.DoEvents();
              string state = FlowWindow(window, owner, flag);
              if (desktop.HasExited) reason = "桌宠已退出";
              else if (state == "background") {
                // 系统切换焦点的瞬间前台可能短暂不是游戏，离开超过半秒才算切走；记下抢走前台的是哪个程序，方便查是谁打断了扫图
                if (!away.IsRunning) away.Start();
                else if (away.ElapsedMilliseconds > 500) {
                  uint front;
                  GetWindowThreadProcessId(GetForegroundWindow(), out front);
                  string name;
                  try { using (var p = Process.GetProcessById((int)front)) name = p.ProcessName; } catch { name = "未知程序"; }
                  reason = "游戏不在前台（当时前台是 " + name + "）";
                }
              }
              else if (state != "ok") reason = state == "stopped" ? "已叫停" : "游戏窗口已关闭";
              else away.Reset();
            } while (reason == null && !finish.WaitOne(10));
          }
        } catch (Exception e) { reason = e.Message; }
        finally {
          if (mh != IntPtr.Zero) UnhookWindowsHookEx(mh);
          if (kh != IntPtr.Zero) UnhookWindowsHookEx(kh);
          GC.KeepAlive(mouse); GC.KeepAlive(keyboard);
          ready.Set();
        }
      });
      watcher.IsBackground = true;
      watcher.Start();
      ready.WaitOne();
    }
    public void Check() {
      // 短暂离开前台由监听线程计时判断，这里只管叫停和窗口关闭
      string state = FlowWindow(window, owner, flag);
      if (reason != null || state == "stopped" || state == "gone")
        throw new OperationCanceledException(reason ?? (state == "stopped" ? "已叫停" : "游戏窗口已关闭"));
    }
    public void Press(byte key) { Press(key, false); }
    // force 为 true 时用于中断后关大地图：不看叫停和接管，只要游戏还在前台就按
    public void Press(byte key, bool force) {
      if (!force) {
        Check();
        // 按键发给前台窗口，游戏短暂不在前台时等它回来；离开超过半秒监听线程会让 Check 抛出
        while (GetForegroundWindow() != new IntPtr(window) || IsIconic(new IntPtr(window))) { Thread.Sleep(20); Check(); }
      }
      else if (GetForegroundWindow() != new IntPtr(window) || IsIconic(new IntPtr(window))) throw new OperationCanceledException("游戏不在前台");
      byte scan = (byte)MapVirtualKey(key, 0);
      keybd_event(key, scan, 0, UIntPtr.Zero);
      try { Thread.Sleep(40); } finally { keybd_event(key, scan, 2, UIntPtr.Zero); }
    }
    public void Drag(double fx, double fy, int dx, int dy) {
      Check();
      RECT rect;
      var origin = new POINT();
      if (!GetClientRect(new IntPtr(window), out rect) || !ClientToScreen(new IntPtr(window), ref origin))
        throw new InvalidOperationException("取不到客户区");
      int x = origin.X + (int)(fx*rect.R), y = origin.Y + (int)(fy*rect.B);
      // 绝对定位也走 SendInput，监听线程可以分清程序和用户的移动。
      var mouse = new INPUT { type = 0 };
      mouse.mi.dx = (int)Math.Round((x-GetSystemMetrics(76))*65535.0/Math.Max(1,GetSystemMetrics(78)-1));
      mouse.mi.dy = (int)Math.Round((y-GetSystemMetrics(77))*65535.0/Math.Max(1,GetSystemMetrics(79)-1));
      mouse.mi.dwFlags = 0xC001;
      Action send = () => {
        if (SendInput(1,new[]{mouse},Marshal.SizeOf(typeof(INPUT))) != 1) throw new InvalidOperationException("游戏未接受鼠标输入");
      };
      send();
      Thread.Sleep(35);
      // 核对光标真的落在了算出来的点上、且点上是游戏窗口，免得 DPI 换算偏了或被别的窗口盖住时在别处按下拖动
      POINT now;
      GetCursorPos(out now);
      if (Math.Abs(now.X-x) > 2 || Math.Abs(now.Y-y) > 2 || GetAncestor(WindowFromPoint(now), 2) != new IntPtr(window))
        throw new InvalidOperationException("鼠标没有落在游戏窗口内");
      // 游戏只认真的鼠标移动事件：原地来回挪 1 像素，再等一会儿才按下
      mouse.mi.dwFlags=1; mouse.mi.dx=1; mouse.mi.dy=0;
      send();
      mouse.mi.dx=-1;
      send();
      Thread.Sleep(150);
      Check();
      mouse.mi.dx=mouse.mi.dy=0;
      mouse.mi.dwFlags=2;
      send();
      try {
        Thread.Sleep(120);
        int steps=Math.Max(1,(int)Math.Ceiling(Math.Max(Math.Abs(dx),Math.Abs(dy))/(double)Math.Max(4,rect.R/192)));
        for (int i=1;i<=steps;i++) {
          Check();
          mouse.mi.dwFlags=1;
          mouse.mi.dx=dx*i/steps-dx*(i-1)/steps; mouse.mi.dy=dy*i/steps-dy*(i-1)/steps;
          send();
          Thread.Sleep(30);
        }
        Thread.Sleep(400);
      } finally {
        mouse.mi.dx=mouse.mi.dy=0;
        mouse.mi.dwFlags=4;
        send();
      }
    }
    public void Dispose() {
      finish.Set(); watcher.Join();
      finish.Dispose(); ready.Dispose();
    }
  }

  // 比较安全内框的缩图，只在有地形的重叠处估算拖动量。NaN 表示黑雾或相关不足。
  public static double MeasureRoadDrag(Bitmap before, Bitmap after, bool vertical) {
    int w=144, h=Math.Max(16,(int)Math.Round(w*(double)before.Height/before.Width));
    if (before.Size != after.Size) throw new ArgumentException("游戏分辨率变了");
    var bounds=new Rectangle(0,0,before.Width,before.Height);
    byte[] a=ReadMapPixels(before,bounds,w,h), b=ReadMapPixels(after,bounds,w,h);
    double best=-1;
    int shift=0, span=vertical?h:w;
    for (int d=-span*2/3;d<=span*2/3;d++) {
      double sa=0,sb=0,saa=0,sbb=0,sab=0;
      int n=0;
      for(int y=h/9;y<h*.83;y+=2) for(int x=w/10;x<w*.90;x+=2) {
        int u=vertical?x:x+d,v=vertical?y+d:y;
        if(u<w/10 || u>=w*.9 || v<h/9 || v>=h*.83) continue;
        int i=(y*w+x)*3,j=(v*w+u)*3;
        if(a[j+1]<48 || b[i+1]<48) continue;
        int p=a[j+1],q=b[i+1]; n++; sa+=p;sb+=q;saa+=p*p;sbb+=q*q;sab+=p*q;
      }
      if(n<Math.Max(14,w*h/180)) continue;
      double va=saa-sa*sa/n,vb=sbb-sb*sb/n;
      if(Math.Min(va,vb)<100*n) continue;
      double score=(sab-sa*sb/n)/Math.Sqrt(va*vb);
      if(score>best) { best=score; shift=d; }
    }
    return best>=.80 ? shift*(vertical?before.Height:before.Width)/(double)span : double.NaN;
  }

  // 地图静止检测比较全色缩图，在无可用地形的黑雾中也能等待动画稳定。
  public static double RoadFrameDifference(Bitmap before, Bitmap after) {
    var region=new RectangleF(before.Width*.12f,before.Height*.13f,before.Width*.75f,before.Height*.68f);
    byte[] a=ReadMapPixels(before,region,64,36), b=ReadMapPixels(after,region,64,36);
    double diff=0;
    for(int i=0;i<a.Length;i++) diff+=Math.Abs(a[i]-b[i]);
    return diff/a.Length;
  }

  public static bool RoadDefaultZoom(Bitmap map) {
    var strip = ReadMapPixels(map, new RectangleF(map.Width*.485f,map.Height*.9315f,map.Width*.030f,map.Height*.002f),31,1);
    int middle=0, rail=0;
    for (int x=13;x<=17;x++) middle+=strip[x*3+1];
    for (int x=1;x<=5;x++) rail+=strip[x*3+1]+strip[(30-x)*3+1];
    return middle/5.0-rail/10.0>55;
  }

  // 只保留角色附近的一小块地形。也可从刚打开的大地图正中取样，单独核对小地图的位置。
  public static void SaveRoadPatch(Bitmap frame, bool mapCenter, string output) {
    double radius=frame.Width*(mapCenter?.12:MinimapRadius), x=frame.Width*(mapCenter?.5:MinimapCenterX);
    double y=frame.Height*(mapCenter?.5:MinimapCenterY);
    using (var patch=new Bitmap(1600,900,PixelFormat.Format24bppRgb)) {
      using (var g=Graphics.FromImage(patch)) {
        g.InterpolationMode=InterpolationMode.HighQualityBilinear;
        g.PixelOffsetMode=PixelOffsetMode.Half;
        float r=(float)(patch.Width*MinimapRadius);
        var dest=new RectangleF((float)(patch.Width*MinimapCenterX)-r,(float)(patch.Height*MinimapCenterY)-r,2*r,2*r);
        g.DrawImage(frame,dest,new RectangleF((float)(x-radius),(float)(y-radius),(float)(2*radius),(float)(2*radius)),GraphicsUnit.Pixel);
      }
      patch.Save(output,ImageFormat.Png);
    }
  }

  // 标题是白字，区域名是浅金字。先分离字色，再交给本机 OCR，避免读进地形和地名。
  public static void SaveRoadTitle(Bitmap frame, bool region, string output) {
    float left=region?.405f:.047f, right=region?.595f:.107f;
    float top=region?.035f:.027f, bottom=region?.068f:.061f;
    int w=(int)((right-left)*3840), h=Math.Max(24,(int)((bottom-top)*3840*frame.Height/frame.Width));
    byte[] raw=ReadMapPixels(frame,new RectangleF(left*frame.Width,top*frame.Height,(right-left)*frame.Width,(bottom-top)*frame.Height),w,h);
    var mask=new byte[w*h];
    var columns=new int[w];
    for(int i=0;i<mask.Length;i++) {
      int b=raw[3*i],g=raw[3*i+1],r=raw[3*i+2];
      if(region ? r>170 && g>164 && b>118 && g-b>=5 && g-b<64 && r-g>=-12 && r-g<36 :
         Math.Min(r,Math.Min(g,b))>157 && Math.Max(r,Math.Max(g,b))-Math.Min(r,Math.Min(g,b))<42) {
        mask[i]=1; columns[i%w]++;
      }
    }
    int start=0,end=w;
    if(region) {
      // 从标题中心向两边走，大段空白之后的装饰与地图文字都舍去。
      int gap=0;
      for(int x=w/2;x>=0;x--) { gap=columns[x]>=3?0:gap+1; if(gap>h*.38) {start=x+gap;break;} }
      gap=0;
      for(int x=w/2;x<w;x++) { gap=columns[x]>=3?0:gap+1; if(gap>h*.38) {end=x-gap+1;break;} }
      int extent=Math.Min(w/2-start,end-w/2);
      start=w/2-extent; end=w/2+extent;
    }
    int width=Math.Max(1,end-start)+24;
    using(var bitmap=new Bitmap(width,h+24,PixelFormat.Format24bppRgb)) {
      var data=bitmap.LockBits(new Rectangle(0,0,width,h+24),ImageLockMode.WriteOnly,PixelFormat.Format24bppRgb);
      try {
        var line=new byte[width*3];
        for(int y=0;y<h+24;y++) {
          for(int x=0;x<width;x++) {
            byte c=(y<12 || y>=h+12 || x<12 || x>=12+end-start || mask[(y-12)*w+start+x-12]==0)?(byte)255:(byte)0;
            line[x*3]=line[x*3+1]=line[x*3+2]=c;
          }
          Marshal.Copy(line,0,IntPtr.Add(data.Scan0,y*data.Stride),line.Length);
        }
      } finally {bitmap.UnlockBits(data);}
      bitmap.Save(output,ImageFormat.Png);
    }
  }

  // 比较按相同画面比例提取的字形，允许缩放和 JPEG 造成少量笔画边缘变化。
  public static double RoadTitleSimilarity(Bitmap a, Bitmap b) {
    if(Math.Abs(a.Width-b.Width)>Math.Max(10,a.Width*.09) || Math.Abs(a.Height-b.Height)>12) return 0;
    int width=Math.Min(a.Width,b.Width), height=72;
    byte[] first=ReadMapPixels(a,new Rectangle(0,0,a.Width,a.Height),width,height);
    byte[] second=ReadMapPixels(b,new Rectangle(0,0,b.Width,b.Height),width,height);
    double score=1;
    for(int pass=0;pass<2;pass++) {
      int count=0, hits=0;
      for(int y=2;y<height-2;y++) for(int x=2;x<width-2;x++) {
        if(first[(y*width+x)*3]>127) continue;
        count++;
        bool hit=false;
        for(int j=-2;j<=2 && !hit;j++) for(int i=-2;i<=2;i++) if(second[((y+j)*width+x+i)*3]<127) { hit=true; break; }
        if(hit) hits++;
      }
      if(count<80) return 0;
      score=Math.Min(score,hits/(double)count);
      byte[] swap=first;first=second;second=swap;
    }
    return score;
  }

  // 扫图时判断这一屏有多少能拼进去的地形：和拼图用同一套缩图与地形掩码，只算拼图会复制的安全内框，黑雾里的金线、边界和图标不算。
  public static double RoadTerrainShare(Bitmap frame) {
    double divisor=Math.Max(1,frame.Width/440.0);
    int tw=(int)Math.Round(frame.Width/divisor), th=(int)Math.Round(frame.Height/divisor);
    int cell=Math.Max(2,tw/200), cols=(tw+cell-1)/cell, rows=(th+cell-1)/cell;
    bool[] mask=ScanTerrainMask(ReadMapPixels(frame,new Rectangle(0,0,frame.Width,frame.Height),tw,th),tw,th,cell);
    int total=0, land=0;
    for(int y=0;y<rows;y++) for(int x=0;x<cols;x++) {
      double u=(x+.5)/cols, v=(y+.5)/rows;
      if(u<.055 || u>.936 || v<.10 || v>.89 || (v>.74 && (u<.105 || u>.845))) continue;
      total++;
      if(mask[y*cols+x]) land++;
    }
    return land/(double)total;
  }
}
