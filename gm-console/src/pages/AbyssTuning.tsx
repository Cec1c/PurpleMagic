import { useEffect, useState } from "react";
import { LoaderCircle, RefreshCw, Sparkles } from "lucide-react";
import { useLive } from "../api/context";
import { Field } from "../ui";

const RARITY_OPTIONS = [
  { value: "epic", label: "只掉史诗（epic）" },
  { value: "vendor", label: "原厂全档 0~4（vendor）" },
  { value: "4,3", label: "史诗 + 稀有（4,3）" },
];

// 深渊爆率调参：三个值都由游戏侧运行时文件承载，保存即生效、不踢线不重启。
export function AbyssTuningPage() {
  const live = useLive();
  const [scale, setScale] = useState("1");
  const [rarity, setRarity] = useState("epic");
  const [window, setWindow] = useState("1000000");
  const [current, setCurrent] = useState("");
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);

  function apply(v: { scale: number; rarity: string; window: string }) {
    setScale(String(v.scale));
    setRarity(v.rarity);
    setWindow(v.window);
    setCurrent(`倍率 ${v.scale} · 稀有度 ${v.rarity} · 窗口 ${v.window || "未设置"}`);
  }

  async function load() {
    if (!live) return;
    setBusy(true); setMessage("");
    try { apply(await live.abyssTuning()); }
    catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  useEffect(() => {
    void load();
    return () => live?.cancelScope("abyssTuning");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [live]);

  async function save() {
    if (!live) return;
    const parsed = Number.parseInt(scale, 10);
    if (!Number.isFinite(parsed)) { setMessage("爆率倍率必须是整数"); return; }
    setBusy(true); setMessage("");
    try {
      apply(await live.saveAbyssTuning({ scale: parsed, rarity: rarity.trim(), window: window.trim() }));
      setMessage("已保存，下一局深渊即按新值结算");
    } catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  return <div className="form-layout">
    <section className="glass content-panel">
      <div className="panel-heading"><h2><Sparkles size={18} /> 深渊设置</h2></div>
      <div className="form-section">
        <h3>爆率与史诗窗口</h3>
        <p>命中率 = PVF 表 rate × 倍率（分母固定 1001）；每抽命中后再按稀有度档位与史诗窗口过滤。三个值都由游戏服务在结算时重读，保存即生效，不踢线、不重启。</p>
        <Field label="爆率倍率" hint="1 = 原版；10 ≈ 每间 81% 出一件；53 以上每抽必中">
          <input value={scale} inputMode="numeric" onChange={(e) => setScale(e.target.value)} />
        </Field>
        <Field label="稀有度档位" hint="只影响命中之后掉哪一档；epic = 只掉史诗">
          <select value={rarity} onChange={(e) => setRarity(e.target.value)}>
            {!RARITY_OPTIONS.some((o) => o.value === rarity) && (
              <option value={rarity}>{rarity}（服务器当前值）</option>
            )}
            {RARITY_OPTIONS.map((o) => (
              <option key={o.value} value={o.value}>{o.label}</option>
            ))}
          </select>
        </Field>
        <Field label="史诗落地窗口" hint="0~1000000；1000000 = 命中即出；也接受 legacy/off/vendor">
          <input value={window} onChange={(e) => setWindow(e.target.value)} />
        </Field>
        <p>
          <button className="primary" onClick={() => void save()} disabled={busy}>
            {busy ? <LoaderCircle size={16} className="spin" /> : <Sparkles size={16} />} 保存并立即生效
          </button>{" "}
          <button className="secondary" onClick={() => void load()} disabled={busy}>
            <RefreshCw size={16} /> 重新读取
          </button>
        </p>
        {current && <p className="muted">当前生效：{current}</p>}
        {message && <p role="status">{message}</p>}
      </div>
    </section>
  </div>;
}
