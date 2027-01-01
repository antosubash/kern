using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.UI;

/// <summary>
/// Deterministic geometric arrival motif (kolam: symmetric loops drawn around a diamond grid of dots)
/// derived from the application's name and served as a content-hashed SVG mask at <c>/_kern/kolam.svg</c>.
/// </summary>
public sealed class KernKolam
{
    public const string AssetPath = "/_kern/kolam.svg";

    private const int _size = 4;
    private const int _scale = 10;
    private const double _turn = 0.62;
    private const int _maxTries = 32;

    private static readonly (int X, int Y)[] _sides = [(1, 0), (0, 1), (-1, 0), (0, -1)];

    private KernKolam(byte[] body, string digest)
    {
        Body = body;
        Digest = digest;
        Href = $"{AssetPath}?v={digest}";
    }

    public ReadOnlyMemory<byte> Body { get; }

    public string Digest { get; }

    public string Href { get; }

    public static KernKolam ForName(string name)
    {
        string svg = SvgFor(name ?? string.Empty);
        byte[] body = Encoding.UTF8.GetBytes(svg);
        string digest = Convert.ToHexStringLower(SHA256.HashData(body))[..12];
        return new KernKolam(body, digest);
    }

    /// <summary>
    /// Draws a deterministic SVG kolam for <paramref name="name"/>. The same name always produces the same SVG.
    /// </summary>
    public static string SvgFor(string name)
    {
        List<Dot> dots = BuildDots();
        HashSet<Link> links = ChooseLinks(name ?? string.Empty, dots);

        StringBuilder loops = new(2048);
        foreach (Dot dot in dots)
        {
            for (int side = 0; side < 4; side++)
            {
                loops.Append(QuarterPath(dot, side, links));
            }
        }

        StringBuilder spots = new(512);
        foreach (Dot dot in dots)
        {
            spots.Append(CultureInfo.InvariantCulture, $"M{dot.X * 2 * _scale} {dot.Y * 2 * _scale}h0");
        }

        int edge = ((2 * _size) + 1) * _scale;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{-edge} {-edge} {2 * edge} {2 * edge}\" fill=\"none\" stroke=\"#000\" stroke-width=\"1.5\" stroke-linecap=\"round\"><path d=\"{loops}\"/><path d=\"{spots}\" stroke-width=\"3\" opacity=\".75\"/></svg>");
    }

    private static List<Dot> BuildDots()
    {
        List<Dot> dots = [];
        for (int x = -_size; x <= _size; x++)
        {
            for (int y = -_size; y <= _size; y++)
            {
                if (Math.Abs(x) + Math.Abs(y) <= _size)
                {
                    dots.Add(new Dot(x, y));
                }
            }
        }

        return dots;
    }

    private static Dot NextTo(Dot dot, int side) =>
        new(dot.X + _sides[side].X, dot.Y + _sides[side].Y);

    private static Link MakeLink(Dot a, Dot b) =>
        a.CompareTo(b) <= 0 ? new Link(a, b) : new Link(b, a);

    private static List<Link> MirroredGroup(Link link)
    {
        HashSet<Link> group = [];
        int[] signs = [1, -1];
        foreach (int sx in signs)
        {
            foreach (int sy in signs)
            {
                Dot a = new(sx * link.A.X, sy * link.A.Y);
                Dot b = new(sx * link.B.X, sy * link.B.Y);
                group.Add(MakeLink(a, b));
            }
        }

        List<Link> sorted = [.. group];
        sorted.Sort();
        return sorted;
    }

    private static string GroupKey(List<Link> group)
    {
        StringBuilder sb = new();
        foreach (Link link in group)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{link.A.X},{link.A.Y}-{link.B.X},{link.B.Y};");
        }

        return sb.ToString();
    }

    private static bool IsConnected(List<Dot> dots, HashSet<Link> links)
    {
        HashSet<Dot> seen = [new Dot(0, 0)];
        Stack<Dot> todo = new();
        todo.Push(new Dot(0, 0));

        while (todo.Count > 0)
        {
            Dot current = todo.Pop();
            for (int side = 0; side < 4; side++)
            {
                Dot other = NextTo(current, side);
                if (!seen.Contains(other) && links.Contains(MakeLink(current, other)))
                {
                    seen.Add(other);
                    todo.Push(other);
                }
            }
        }

        return seen.Count == dots.Count;
    }

    private static HashSet<Link> ChooseLinks(string name, List<Dot> dots)
    {
        HashSet<Dot> inside = [.. dots];
        Dictionary<string, List<Link>> uniqueGroups = new(StringComparer.Ordinal);
        foreach (Dot dot in dots)
        {
            for (int side = 0; side <= 1; side++)
            {
                Dot neighbor = NextTo(dot, side);
                if (inside.Contains(neighbor))
                {
                    List<Link> group = MirroredGroup(MakeLink(dot, neighbor));
                    uniqueGroups.TryAdd(GroupKey(group), group);
                }
            }
        }

        List<List<Link>> groups = [.. uniqueGroups.OrderBy(static kv => kv.Key, StringComparer.Ordinal).Select(static kv => kv.Value)];

        for (int attempt = 0; attempt < _maxTries; attempt++)
        {
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{attempt}:{name}"));
            HashSet<Link> links = [];
            int keptCount = 0;
            for (int i = 0; i < groups.Count && i < digest.Length; i++)
            {
                if (digest[i] < 190)
                {
                    keptCount++;
                    foreach (Link link in groups[i])
                    {
                        links.Add(link);
                    }
                }
            }

            if (keptCount < groups.Count && IsConnected(dots, links))
            {
                return links;
            }
        }

        HashSet<Link> all = [];
        foreach (List<Link> group in groups)
        {
            foreach (Link link in group)
            {
                all.Add(link);
            }
        }

        return all;
    }

    private static string QuarterPath(Dot dot, int side, HashSet<Link> links)
    {
        int after = (side + 1) % 4;
        (int ax, int ay) = _sides[side];
        (int bx, int by) = _sides[after];

        bool linked0 = links.Contains(MakeLink(dot, NextTo(dot, side)));
        bool linked1 = links.Contains(MakeLink(dot, NextTo(dot, after)));
        double reach0 = linked0 ? 1.0 : _turn;
        double reach1 = linked1 ? 1.0 : _turn;

        double invSqrt2 = Math.Sqrt(0.5);
        double slantX = (bx - ax) * invSqrt2;
        double slantY = (by - ay) * invSqrt2;

        double leaveX = linked0 ? slantX : bx;
        double leaveY = linked0 ? slantY : by;
        double arriveX = linked1 ? slantX : -ax;
        double arriveY = linked1 ? slantY : -ay;

        double pull = (linked0 && linked1) ? 0.3 : (linked0 || linked1) ? 0.44 : _turn * 0.56;

        double x = dot.X * 2.0;
        double y = dot.Y * 2.0;

        double sx = x + (ax * reach0);
        double sy = y + (ay * reach0);
        double ex = x + (bx * reach1);
        double ey = y + (by * reach1);

        double c1x = sx + (leaveX * pull);
        double c1y = sy + (leaveY * pull);
        double c2x = ex - (arriveX * pull);
        double c2y = ey - (arriveY * pull);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"M{Math.Round(sx * _scale)} {Math.Round(sy * _scale)}C{Math.Round(c1x * _scale)} {Math.Round(c1y * _scale)} {Math.Round(c2x * _scale)} {Math.Round(c2y * _scale)} {Math.Round(ex * _scale)} {Math.Round(ey * _scale)}");
    }

    private readonly record struct Dot(int X, int Y) : IComparable<Dot>
    {
        public int CompareTo(Dot other)
        {
            int cmp = X.CompareTo(other.X);
            return cmp != 0 ? cmp : Y.CompareTo(other.Y);
        }
    }

    private readonly record struct Link(Dot A, Dot B) : IComparable<Link>
    {
        public int CompareTo(Link other)
        {
            int cmp = A.CompareTo(other.A);
            return cmp != 0 ? cmp : B.CompareTo(other.B);
        }
    }
}
