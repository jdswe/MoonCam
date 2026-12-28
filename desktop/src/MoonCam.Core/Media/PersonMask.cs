namespace MoonCam.Core.Media;

/// <summary>
/// Cleans the raw person mask before it is used: holes inside the person (a hand over the face) are filled, small
/// islands away from the person (a poster on the wall) are dropped, and small changes are smoothed so the outline
/// does not flicker.
/// </summary>
internal static class PersonMask
{
    private const int Person = 128;

    /// <summary>Follows real movement at once and evens out the small changes that make edges shimmer.</summary>
    public static void Smooth(byte[] mask, byte[] previous)
    {
        for (var i = 0; i < mask.Length; i++)
        {
            int change = mask[i] - previous[i], size = Math.Abs(change);
            if (size < 90)
                mask[i] = (byte)(previous[i] + change * (size < 30 ? 2 : 3) / 4);
        }
    }

    public static void Clean(byte[] mask, int w, int h)
    {
        var region = new int[mask.Length]; // 0 = not visited
        var regions = new List<(bool Person, int Area, bool Border)> { default };
        var queue = new int[mask.Length];
        for (var start = 0; start < mask.Length; start++)
        {
            if (region[start] != 0) continue;
            var person = mask[start] >= Person;
            int id = regions.Count, head = 0, tail = 0;
            var border = false;
            queue[tail++] = start;
            region[start] = id;
            while (head < tail)
            {
                int i = queue[head++], x = i % w, y = i / w;
                border |= x == 0 || y == 0 || x == w - 1 || y == h - 1;
                if (x > 0) Visit(i - 1);
                if (x < w - 1) Visit(i + 1);
                if (y > 0) Visit(i - w);
                if (y < h - 1) Visit(i + w);
            }
            regions.Add((person, tail, border));

            void Visit(int n)
            {
                if (region[n] != 0 || mask[n] >= Person != person) return;
                region[n] = id;
                queue[tail++] = n;
            }
        }

        var largest = regions.Where(r => r.Person).Select(r => r.Area).DefaultIfEmpty().Max();
        // A big hole is the room seen past an elbow. A small one is the person, seen badly.
        var hole = Math.Max(1, mask.Length / 90);
        bool IsHole(int id) => regions[id] is { Person: false, Border: false } r && r.Area <= hole;
        // Hands come in from the side of the picture; an island in the middle of it is not part of the person.
        bool IsIsland(int id) => regions[id] is { Person: true, Border: false } r && r.Area < largest / 4;

        var ends = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            if (IsHole(region[i])) mask[i] = 255;
            else if (IsIsland(region[i])) queue[ends++] = i;
        }
        // Drop the islands together with the soft rim around them.
        for (int depth = 0, from = 0; depth < 5 && from < ends; depth++)
        {
            var to = ends;
            for (; from < to; from++)
            {
                int i = queue[from], x = i % w, y = i / w;
                mask[i] = 0;
                if (x > 0) Drop(i - 1);
                if (x < w - 1) Drop(i + 1);
                if (y > 0) Drop(i - w);
                if (y < h - 1) Drop(i + w);
            }
        }

        void Drop(int n)
        {
            if (mask[n] is 0 or >= Person || ends == queue.Length) return;
            mask[n] = 0;
            queue[ends++] = n;
        }
    }
}
