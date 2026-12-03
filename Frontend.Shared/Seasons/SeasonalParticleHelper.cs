using System.Globalization;

namespace Frontend.Shared.Seasons;

/// <summary>Общие примитивы для сезонных декораций: стабильный ГПСЧ, CSS-форматирование и частицы конфетти.</summary>
public static class SeasonalParticleHelper
{
    public readonly record struct DriftParticle(double X, double Size, double Fall, double Delay, double Opacity, double Sway, double Drift, int Variant);

    public readonly record struct BurstParticle(double X, double Y, double Dx, double Dy, double Rot, double Delay, double Size, string Color, int Shape);

    public static string Css(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string DriftStyle(DriftParticle p) =>
        $"--x:{Css(p.X)}%;--size:{Css(p.Size)}px;--fall:{Css(p.Fall)}s;--delay:{Css(p.Delay)}s;--o:{Css(p.Opacity)};--sway:{Css(p.Sway)}px;--drift:{Css(p.Drift)}vw";

    public static string BurstStyle(BurstParticle p) =>
        $"--cx:{Css(p.X)}vw;--cy:{Css(p.Y)}vh;--dx:{Css(p.Dx)}vw;--dy:{Css(p.Dy)}vh;--rot:{Css(p.Rot)}deg;--cdelay:{Css(p.Delay)}s;--csize:{Css(p.Size)}px;--cc:{p.Color}";

    public static DriftParticle[] MakeDrift(int count, int seed, double minSize, double maxSize, double minFall, double maxFall,
        double minSway = 8, double maxSway = 24, double driftMin = 0, double driftMax = 0, bool negativeDelay = true, int variants = 3)
    {
        var random = new Random(seed);
        double Between(double min, double max) => min + random.NextDouble() * (max - min);
        return Enumerable.Range(0, count).Select(i =>
        {
            var x = (i + Between(.1, .9)) * 100.0 / count;
            var fall = Between(minFall, maxFall);
            var delay = negativeDelay ? -Between(0, maxFall) : Between(0, 2.2);
            var drift = driftMax == driftMin ? driftMin : Between(driftMin, driftMax);
            return new DriftParticle(x, Between(minSize, maxSize), fall, delay, Between(.6, .92), Between(minSway, maxSway), drift, i % variants);
        }).ToArray();
    }

    public static BurstParticle[] MakeBurst(SeasonalCelebration kind, string[] palette, double originX = 50, double originY = 82)
    {
        var count = kind == SeasonalCelebration.Milestone ? 28 : 18;
        return Enumerable.Range(0, count).Select(i =>
        {
            var angle = -Math.PI * (0.12 + 0.76 * Random.Shared.NextDouble());
            var speed = 18 + Random.Shared.NextDouble() * 38;
            return new BurstParticle(
                originX + (Random.Shared.NextDouble() - 0.5) * 26,
                originY + (Random.Shared.NextDouble() - 0.5) * 6,
                Math.Cos(angle) * speed * 1.15,
                Math.Sin(angle) * speed,
                Random.Shared.Next(-420, 420),
                Random.Shared.NextDouble() * 0.18,
                Random.Shared.Next(7, 13),
                palette[i % palette.Length],
                i % 3);
        }).ToArray();
    }
}
