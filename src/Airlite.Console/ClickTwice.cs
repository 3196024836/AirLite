// ClickTwice.cs — 不可逆操作（删除、覆盖、放弃）的“再点一次确认”判定：第一次点只进入待确认，
// 5 秒内对同一对象再点才算数。不含界面，便于单测；界面接线见 Ui.TwiceGate。
namespace AirLite.Gui;

/// <summary>“再点一次确认”的判定。</summary>
internal sealed class ClickTwice
{
    /// <summary>待确认的有效时长。</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private string? armedKey; // 待确认的对象；null = 没有待确认
    private DateTime armedAt; // 进入待确认的时刻

    /// <summary>点一次。</summary>
    /// <param name="key">这次点的对象（例如密钥名）。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>true = 这次是确认，应当执行；false = 刚进入待确认（换了对象或超时也重新待确认）。</returns>
    public bool Click(string key, DateTime now)
    {
        bool confirmed = armedKey == key && now >= armedAt && now - armedAt < Window; // 同一对象、时限内
        armedKey = confirmed ? null : key;
        armedAt = now;
        return confirmed;
    }

    /// <summary>取消待确认。</summary>
    public void Reset() => armedKey = null;
}
