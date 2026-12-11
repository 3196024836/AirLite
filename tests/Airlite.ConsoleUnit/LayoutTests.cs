using AirLite.Gui;

/// <summary>自适应排版：列数、叠栏的性质测试。</summary>
internal static class LayoutTests
{
    /// <summary>跑全部用例。</summary>
    /// <param name="check">断言。</param>
    public static void Run(Action<string, bool, string> check)
    {
        Random rnd = new(20261212); // 固定种子
        string bad = ""; // 第一个反例
        for (int i = 0; i < 5000 && bad.Length == 0; i++)
        {
            double w = rnd.Next(5) == 0 ? new[] { 0, -5, double.NaN, double.PositiveInfinity }[rnd.Next(4)] : rnd.NextDouble() * 3000; // 宽度（含坏值）
            double min = 200 + rnd.NextDouble() * 400; // 卡片最窄
            int count = rnd.Next(0, 9), max = rnd.Next(1, 5); // 卡片数、最多列
            int n = LayoutLogic.Columns(w, min, count, max); // 列数
            int wider = LayoutLogic.Columns(double.IsFinite(w) ? w + rnd.NextDouble() * 500 : w, min, count, max); // 更宽时
            bool ok = n >= 1 && n <= max && n <= Math.Max(count, 1)
                && (n == 1 || n * min + (n - 1) * LayoutLogic.Gap <= w + 1e-9) // 多列时每列都不窄于 min
                && wider >= n; // 变宽不会变少列
            if (!ok)
            {
                bad = $"w={w} min={min} count={count} max={max} → {n}（更宽 {wider}）";
            }
        }

        check("自适应：列数在 1..max、不多于卡片数、多列时每列够宽、变宽不减列（5000 组随机）", bad.Length == 0, bad);
        check("自适应：1280 宽放 2 列账号卡，2400 宽放 3 列", LayoutLogic.Columns(1280 - 64, 420, 5, 3) == 2 && LayoutLogic.Columns(2400, 420, 5, 3) == 3, "");
        check("自适应：订阅页窄于 360+16+480 时叠成一栏，宽时并排，宽度坏值也叠", LayoutLogic.Stack(800, 360, 480) && !LayoutLogic.Stack(1000, 360, 480) && LayoutLogic.Stack(double.NaN, 360, 480), "");
    }
}
