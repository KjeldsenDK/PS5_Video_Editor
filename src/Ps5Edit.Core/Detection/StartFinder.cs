namespace Ps5Edit.Core.Detection;

/// <summary>
/// Finds the exact frame a menu begins within the GOP before the first menu keyframe.
/// The moment a game is paused its picture freezes while the menu fades in. So each step from one frame to the next is either
/// motion (cells change independently of each other), a fade (one tone curve applied to the whole frozen picture, or a mix with
/// the menu picture, explains the change) or a jump. The menu begins with the first step of the unbroken series of fades that
/// leads to it, or with the jump.
/// </summary>
internal static class StartFinder
{
    /// <summary>Average change (10-bit codes) below which a frame is a repeat. 30 fps games show every frame twice.</summary>
    private const float Repeat = 0.6f;
    /// <summary>Share of the change one tone curve must explain. Measured: motion 0-0.1, fades 0.64-0.99.</summary>
    private const float FrozenShare = 0.6f;
    /// <summary>Share of the change a move straight towards the menu picture must explain. Measured: motion below 0.4.</summary>
    private const float TowardsMenuShare = 0.7f;
    private const float JumpLevel = 25;
    /// <summary>A frame this close to the menu keyframe already shows it (compression noise and 8-bit rounding included).</summary>
    private const float SamePicture = 2;

    /// <param name="frames">Cell averages of all frames of the GOP; the first one is gameplay.</param>
    /// <param name="menu">Cell averages of the first menu keyframe, right after the last frame.</param>
    /// <returns>Index of the first frame to cut, or frames.Count when only the keyframe itself is new.</returns>
    public static int Find(IReadOnlyList<float[]> frames, float[] menu, bool still)
    {
        int n = frames.Count;
        float[] F(int k) => k < n ? frames[k] : menu;
        var step = new float[n + 1]; var toMenu = new float[n + 1]; var veil = new bool[n + 1]; var fade = new bool[n + 1];
        toMenu[0] = Distance(F(0), menu);
        for (int k = 1; k <= n; k++)
        {
            step[k] = Distance(F(k - 1), F(k));
            toMenu[k] = Distance(F(k), menu);
            veil[k] = step[k] >= Repeat && StdDev(F(k)) <= 0.97f * StdDev(F(k - 1)) && FrozenPart(F(k - 1), F(k)) >= FrozenShare;
            fade[k] = veil[k] || step[k] >= Repeat && TowardsMenu(F(k - 1), F(k), menu) >= TowardsMenuShare;
        }
        bool IsRepeat(int k) => step[k] < (k == n ? SamePicture : Repeat);

        int start = still ? Settled(toMenu) : Jump(step, toMenu) ?? LastFade(fade) ?? SteadyApproach(toMenu, IsRepeat);
        // A small change in front of a veil is the HUD going away while the game still runs, not a panel coming in.
        bool veiled = start <= n && veil[start];
        for (int k = start - 1; k >= 1; k--)
        {
            if (fade[k] || !veiled && SlidesIn(F(k - 1), F(k), toMenu[k - 1] - toMenu[k], toMenu[0])) { start = k; veiled |= veil[k]; }
            else if (!IsRepeat(k)) break;
        }
        return start;
    }

    /// <summary>First frame from which on the picture stays (nearly) that of the menu keyframe.</summary>
    private static int Settled(float[] toMenu)
    {
        int k = toMenu.Length - 1;
        while (k > 1 && toMenu[k - 1] < SamePicture) k--;
        return k;
    }

    /// <summary>A hard change to something like the menu keyframe that stays: menus that appear without a fade.</summary>
    private static int? Jump(float[] step, float[] toMenu)
    {
        int? best = null;
        var motion = new List<float>();
        float after = 0;
        var closest = new float[step.Length];
        for (int k = step.Length - 1; k >= 1; k--) closest[k] = after = Math.Max(after, toMenu[k]);
        for (int k = 1; k < step.Length; k++)
        {
            motion.Sort();
            float usual = motion.Count > 0 ? motion[motion.Count / 2] : 0;
            if (step[k] >= Math.Max(JumpLevel, 4 * usual) && closest[k] <= 0.6f * toMenu[k - 1] && (best is not int b || step[k] > step[b])) best = k;
            if (step[k] >= Repeat) motion.Add(step[k]);
        }
        return best;
    }

    private static int? LastFade(bool[] fade)
    {
        int k = Array.LastIndexOf(fade, true);
        return k > 0 ? k : null;
    }

    /// <summary>Menus that slide or pop in: the unbroken series of steps that each bring the picture closer to the menu.</summary>
    private static int SteadyApproach(float[] toMenu, Func<int, bool> isRepeat)
    {
        int start = toMenu.Length - 1;
        for (int k = start; k >= 1; k--)
        {
            if (toMenu[k - 1] - toMenu[k] >= 0.04f * toMenu[0]) start = k;
            else if (!isRepeat(k)) break;
        }
        return start;
    }

    /// <summary>A panel moves in while the rest of the picture stands still.</summary>
    private static bool SlidesIn(float[] a, float[] b, float approach, float whole)
    {
        if (approach < 0.02f * whole) return false;
        int same = 0;
        for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) < 1.5f) same++;
        return same >= 0.5f * a.Length && same <= 0.97f * a.Length;
    }

    private static float Distance(float[] a, float[] b)
    {
        float s = 0;
        for (int i = 0; i < a.Length; i++) s += Math.Abs(a[i] - b[i]);
        return s / a.Length;
    }

    private static float StdDev(float[] v)
    {
        double s = 0, q = 0;
        foreach (float x in v) { s += x; q += x * x; }
        return (float)Math.Sqrt(Math.Max(q / v.Length - s / v.Length * (s / v.Length), 0));
    }

    /// <summary>How much of the change from a to b is a crossfade to the menu picture: every cell goes the same part of its way.</summary>
    private static float TowardsMenu(float[] a, float[] b, float[] menu)
    {
        double change = 0, way = 0, both = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double c = b[i] - a[i], w = menu[i] - a[i];
            change += c * c; way += w * w; both += c * w;
        }
        return both > 0.03 * way && change > 0 ? (float)(both * both / (way * change)) : 0;
    }

    /// <summary>
    /// How much of the change from a to b depends only on the brightness of the cell: 1 for a fade over a frozen picture, 0 for motion.
    /// The cells are put in 24 groups of equal brightness; a common change within a group (its median) counts as explained.
    /// </summary>
    private static float FrozenPart(float[] a, float[] b)
    {
        const int groups = 24;
        var keys = (float[])a.Clone();
        var change = new float[a.Length];
        float total = 0, rest = 0;
        for (int i = 0; i < a.Length; i++) { change[i] = b[i] - a[i]; total += Math.Abs(change[i]); }
        Array.Sort(keys, change);
        for (int g = 0; g < groups; g++)
        {
            var part = change.AsSpan(g * change.Length / groups, (g + 1) * change.Length / groups - g * change.Length / groups);
            part.Sort();
            float median = part[part.Length / 2];
            foreach (float c in part) rest += Math.Abs(c - median);
        }
        return total > 0 ? 1 - rest / total : 0;
    }
}
