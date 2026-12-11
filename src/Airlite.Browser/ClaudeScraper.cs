namespace Airlite.Browser;

/// <summary>
/// Claude 检测页（ip.net.coffee/claude/ 同款 DOM）的读数抓取脚本。只读页面上的结论文字，不判定；判定在 Guard（ClaudeCheck）。
/// 某项还在加载（带 .loading-bar）或认不出时就不给这一项，Guard 会把缺项算“无法判定”。
/// </summary>
internal static class ClaudeScraper
{
    /// <summary>一份完整读数要有的键。</summary>
    public static readonly string[] Keys = ["ip", "score", "region", "dns", "webrtc", "claude", "timezone"];

    /// <summary>页面脚本：返回读数的 JSON 字符串。</summary>
    public const string Script = """
(() => {
  const $ = id => document.getElementById(id);
  const txt = el => el ? el.innerText.trim() : '';
  const loading = el => !el || !!el.querySelector('.loading-bar');
  const rowValue = (box, label) => {
    if (!box) return null;
    for (const row of box.querySelectorAll('.risk-row')) {
      const l = row.querySelector('.risk-label');
      if (l && txt(l).includes(label)) return txt(row.querySelector('.risk-value') || row);
    }
    return null;
  };
  const r = {};
  const ipEl = $('ipAddrClaude');
  if (!loading(ipEl)) { const m = txt(ipEl).match(/\d{1,3}(\.\d{1,3}){3}|[0-9a-f]{0,4}(:[0-9a-f]{0,4}){2,7}/i); if (m) r.ip = m[0]; }
  const g = $('gaugeScore');
  if (!loading(g)) { const m = txt(g).match(/^\s*(\d{1,3})/); if (m) r.score = parseInt(m[1], 10); }
  const w = $('regionWarn');
  if (w && r.score !== undefined) {
    const shown = getComputedStyle(w).display !== 'none' && txt(w) !== '';
    r.region = shown ? 'restricted' : 'ok';
    if (shown) r.regionDetail = txt(w).slice(0, 80);
  }
  const leak = (id, key) => {
    const box = $(id);
    if (loading(box)) return;
    const s = rowValue(box, '状态') ?? txt(box);
    if (s.includes('可能泄露')) { r[key] = 'leak'; r[key + 'Detail'] = txt(box).replace(/\s+/g, ' ').slice(0, 80); }
    else if (/未检测到泄露|已禁用或无泄露|加密或未暴露出口/.test(s)) r[key] = 'safe';
  };
  leak('dnsLeakContent', 'dns');
  leak('udpLeakContent', 'webrtc');
  const avail = $('claudeAvailContent');
  if (!loading(avail)) {
    const s = rowValue(avail, 'claude.ai');
    if (s !== null) {
      if (s.includes('不可访问')) r.claude = 'blocked';
      else if (/正常|良好|较慢/.test(s)) r.claude = 'ok';
      if (r.claude) r.claudeDetail = s.replace(/\s+/g, ' ').slice(0, 40);
    }
  }
  const dev = $('deviceContent');
  if (!loading(dev)) {
    const s = rowValue(dev, '时区');
    if (s !== null) {
      if (/时区不一致|不推荐使用中国大陆时区/.test(s)) { r.timezone = 'bad'; r.timezoneDetail = s.replace(/\s+/g, ' ').slice(0, 160); }
      else if (s.includes('时区一致')) r.timezone = 'ok';
    }
  }
  return JSON.stringify(r);
})()
""";
}
