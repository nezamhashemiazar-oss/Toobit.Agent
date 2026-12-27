"""Safety patches for the Telegram Mini App page (applied by build_miniapp.py
and, once, directly to the committed wwwroot/index.html).

- RemoteBackend: a non-JSON reply (502 page, expired session) becomes a
  readable error instead of an unhandled SyntaxError.
- Live (server) mode: placing an order and closing a position ask for
  confirmation first (Telegram showConfirm, falling back to window.confirm).
"""

ENGINE_PATCHES = [
    (
        "const body = await res.json();",
        "let body; try { body = await res.json(); } catch (_) { throw new EngineError(res.status === 401 ? 'Session expired: close and reopen the Mini App from Telegram' : `Server error (HTTP ${res.status})`); }",
        "remote json guard",
    ),
]

TERMINAL_PATCHES = [
    (
        "$('tkSubmit').onclick = async () => {\n  const msg = $('tkMsg'), num = (id) => (+$(id).value > 0 ? +$(id).value : 0), tick = inst().tick, px = (id) => snap(num(id), tick);\n  try {\n",
        "const __confirmLive = (text) => new Promise((resolve) => {\n  if (!S.be || S.be.kind !== 'server') { resolve(true); return; }\n  const wa = window.Telegram && window.Telegram.WebApp;\n  if (wa && wa.initData && typeof wa.showConfirm === 'function') { try { wa.showConfirm(text, (ok) => resolve(!!ok)); return; } catch (_) { /* fall back */ } }\n  resolve(window.confirm(text));\n});\n"
        "$('tkSubmit').onclick = async () => {\n  const msg = $('tkMsg'), num = (id) => (+$(id).value > 0 ? +$(id).value : 0), tick = inst().tick, px = (id) => snap(num(id), tick);\n"
        "  if (!(await __confirmLive(`LIVE order on Toobit: ${S.side} ${fq(num('tkQty'))} ${inst().symbol} ${S.kind}${num('tkLimit') ? ' @ ' + num('tkLimit') : ''}${num('tkSl') ? ' SL ' + num('tkSl') : ''}${num('tkTp') ? ' TP ' + num('tkTp') : ''}. Send it?`))) { msg.className = 'msg'; return; }\n  try {\n",
        "confirm live order",
    ),
    (
        "if (b.dataset.close) { const r = await S.be.closePosition(+b.dataset.close);",
        "if (b.dataset.close) { if (!(await __confirmLive('Close this position at MARKET on Toobit?'))) return; const r = await S.be.closePosition(+b.dataset.close);",
        "confirm close",
    ),
    (
        "else if (b.dataset.half) { const r = await S.be.closePosition(+b.dataset.half, +b.dataset.q / 2);",
        "else if (b.dataset.half) { if (!(await __confirmLive('Close HALF of this position at MARKET on Toobit?'))) return; const r = await S.be.closePosition(+b.dataset.half, +b.dataset.q / 2);",
        "confirm half close",
    ),
]


def apply(text, patches, patch_fn):
    for old, new, label in patches:
        text = patch_fn(text, old, new, label)
    return text


if __name__ == "__main__":
    from pathlib import Path

    def patch(text, old, new, label):
        assert text.count(old) == 1, f"patch '{label}' matched {text.count(old)} times"
        return text.replace(old, new)

    page_path = Path(__file__).resolve().parent.parent / "src" / "Toobit.Agent.Web" / "wwwroot" / "index.html"
    page = page_path.read_text(encoding="utf-8")
    page = apply(page, ENGINE_PATCHES + TERMINAL_PATCHES, patch)
    page_path.write_text(page, encoding="utf-8")
    print(f"patched {page_path}")
