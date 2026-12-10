import { useEffect, useRef, useState } from "react";
import type { PageProps } from "../ui";
import type { Section } from "../domain";
import { useLive } from "../api/context";
import { ApiError, query, segment } from "../api/http";
import { nativeOperation, nativeOperationExpired, type NativeOperation } from "../api/backend";
import type { DTO } from "../api/model";

const operationStore = "purplemagic-s5a9-operation-v1";
function restoreOperation(): NativeOperation | undefined {
  try {
    const v = JSON.parse(sessionStorage.getItem(operationStore) || "null");
    if (v && !v.ephemeral && typeof v.path === "string" && v.path.startsWith("/api/v1/") && typeof v.key === "string" && v.body && typeof v.label === "string") return v;
  } catch {}
}

export function S5A9Page(props: PageProps & { section: Section }) {
  const api = useLive()!;
  const features = props.state.api?.features || {};
  const [busy, setBusy] = useState(false), active = useRef(false);
  const [error, setError] = useState(""), [unknown, setUnknown] = useState(false);
  const [pending, setPending] = useState<NativeOperation | undefined>(restoreOperation);
  const [now, setNow] = useState(Date.now);
  const expired = pending && nativeOperationExpired(pending, now);
  useEffect(() => {
    if (!pending) return;
    setNow(Date.now());
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [pending]);
  const [receipt, setReceipt] = useState<DTO>();
  const [snapshot, setSnapshot] = useState<DTO>();
  const [audit, setAudit] = useState<DTO[]>([]), [bans, setBans] = useState<DTO>();
  const [account, setAccount] = useState(props.character.accountId || "");
  const [password, setPassword] = useState("");
  const [reason, setReason] = useState(""), [banTarget, setBanTarget] = useState("");
  const [banKind, setBanKind] = useState("account");
  const [delivery, setDelivery] = useState(features["s5a9.mail"] ? "mail-item" : "direct-item");
  const [itemId, setItemId] = useState(""), [count, setCount] = useState(1);
  const [upgrade, setUpgrade] = useState(0), [refine, setRefine] = useState(0);
  const [gold, setGold] = useState(1), [text, setText] = useState("");
  const [returnFirst, setReturnFirst] = useState(false);
  const [keyword, setKeyword] = useState(""), [rows, setRows] = useState<DTO[]>([]), [next, setNext] = useState("");
  const [style, setStyle] = useState("both"), [message, setMessage] = useState("");
  const [sender, setSender] = useState("GM公告"), [title, setTitle] = useState("系统公告");
  const [preview, setPreview] = useState<DTO>();
  useEffect(() => { if (props.character.accountId) setAccount(props.character.accountId); }, [props.character.accountId]);
  useEffect(() => {
    try {
      if (pending && !pending.ephemeral) sessionStorage.setItem(operationStore, JSON.stringify(pending));
      else sessionStorage.removeItem(operationStore);
    } catch {}
  }, [pending]);
  const run = async (work: () => Promise<void>) => {
    if (active.current) return;
    active.current = true; setBusy(true); setError(""); setUnknown(false);
    try { await work(); } catch (e) {
      setError((e as Error).message);
      setUnknown(e instanceof ApiError && ["idempotency_outcome_unknown", "network_error", "request_timeout"].includes(e.code));
    } finally { active.current = false; setBusy(false); }
  };
  const refreshAudit = async () => {
    const v = await api.http.fresh<DTO[]>("/api/v1/audit?limit=50"); setAudit(v.data);
  };
  useEffect(() => {
    const controller = new AbortController();
    if (props.section === "query") {
      void api.http.get<DTO>("/api/v1/dashboard", controller.signal).then(v => setSnapshot(v.data.s5a9)).catch(e => { if (e.name !== "AbortError") setError(e.message); });
    }
    if (props.section === "gm" || props.section === "anti-cheat") {
      void api.http.get<DTO[]>("/api/v1/audit?limit=50", controller.signal).then(v => setAudit(v.data)).catch(e => { if (e.name !== "AbortError") setError(e.message); });
      if (features["s5a9.bans"]) void api.http.get<DTO>("/api/v1/security/bans", controller.signal).then(v => setBans(v.data)).catch(e => { if (e.name !== "AbortError") setError(e.message); });
    }
    return () => controller.abort();
  }, [props.section, api, props.state.api?.resources.nativeRefresh?.revision]);
  const begin = (path: string, body: DTO, label: string, ephemeral = false) => {
    setReceipt(undefined); setError(""); setUnknown(false); setPreview(undefined);
    setPending(nativeOperation(path, body, label, ephemeral));
  };
  const search = async (more = false) => {
    const resource = props.section === "quests" ? "quests" : "items";
    const result = await api.http.get<DTO>(query(`/api/v1/${resource}`, { q: keyword, limit: 50, cursor: more ? next : undefined }));
    setRows(more ? [...rows, ...result.data[resource]] : result.data[resource]); setNext(result.page?.nextCursor || "");
  };
  const previewGrant = async () => {
    if (!props.character.id) throw new Error("请先选择收件角色");
    const input = { characterId: props.character.id, delivery, pvfChecksum: api.meta.pvfChecksum,
      ...(delivery === "mail-gold" ? { gold, text } : { itemId: Number(itemId), count, upgrade, refine, ...(delivery === "direct-item" ? { returnFirst } : {}) }) };
    const result = await api.http.post<DTO>("/api/v1/grants/preview", input, crypto.randomUUID());
    if (result.character?.characterId !== props.character.id || result.character?.accountId !== props.character.accountId) throw new Error("确认名单不符，请重新选择角色");
    begin("/api/v1/grants", { planToken: result.planToken, confirm: true }, `${result.character.name}（角色 ${result.character.characterId} / 账号 ${result.character.accountId}）：${delivery === "mail-gold" ? `金币 ${gold}` : `物品 ${itemId} × ${count}，强化 ${upgrade}，锻造 ${refine}`}。${result.nativeFields}`);
    setPreview(result);
  };
  const submit = async () => {
    if (!pending) return;
    if (nativeOperationExpired(pending)) throw new Error("本次确认已过期，请先核对结果，再新建操作。");
    const v = await api.http.post<DTO>(pending.path, pending.body, pending.key);
    setReceipt(v); setPending(undefined); setPassword(""); setPreview(undefined);
    props.notify("操作完成，已收到游戏回执");
  };
  const field = (label: string, input: React.ReactNode) => <label className="field"><span>{label}</span>{input}</label>;
  const metrics: [string, unknown][] = snapshot ? [
    ["账号", snapshot.totalAccounts], ["角色", snapshot.totalCharacters], ["在线角色", snapshot.online],
    ["持久禁用账号", snapshot.disabledAccounts], ["运行态账号封禁规则", snapshot.runtimeBannedAccounts],
    ["近 24 小时活跃账号", snapshot.recent24Hours?.activeAccounts], ["近 24 小时成功登录", snapshot.recent24Hours?.successfulLogins],
    ["近 24 小时失败登录", snapshot.recent24Hours?.failedLogins], ["近 24 小时通关", snapshot.recent24Hours?.dungeonClears],
  ] : [];
  return <div className="s5a9-page" aria-busy={busy}>
    <div className="glass content-panel"><h2>95 级管理</h2><p>当前等级上限 {props.state.api?.maxLevel ?? 90}。角色信息与发放规则由游戏服务提供。</p></div>
    {error && <div className="glass content-panel" role="alert"><p>{error}</p>{unknown && <p>本次结果未确认。请先查看操作审计及实际资产；重试原请求沿用本次确认，新建操作会生成独立请求。</p>}</div>}
    {receipt && <div className="glass content-panel" role="status"><h3>操作回执</h3><p>{receipt.text || "游戏服务已确认执行。"}</p>
      {receipt.characterId && <p>角色 {receipt.characterId}{receipt.mail ? ` · 邮件 ${receipt.mail}` : ""}</p>}
      {receipt.target && <p>目标：{receipt.target}{receipt.action ? ` · ${receipt.action === "unban" ? "已解封" : "已封禁"}` : ""}</p>}
    </div>}
    {pending && <div className="glass content-panel" role="region" aria-label="确认本次操作"><h3>确认本次操作</h3><p>{pending.label}</p>
      {preview?.item?.description && <p>{preview.item.description}</p>}
      {expired && <p role="alert">本次确认已超过 15 分钟或时间无效，不能继续重试。请先核对审计和实际结果，再结束确认并新建操作。</p>}
      <div className="form-footer"><button disabled={busy || !!expired} className="primary" onClick={() => void run(submit)}>确认 / 重试本次请求</button>
        <button disabled={busy} onClick={() => { setPending(undefined); setPreview(undefined); setError(""); setUnknown(false); }}>结束本次确认，允许新建操作</button></div>
    </div>}
    {props.section === "query" && <div className="glass content-panel"><h3>运营概览</h3><div className="field-grid">{metrics.map(([label, value]) => <div key={label}><p>{label}</p><strong>{value == null ? "—" : String(value)}</strong></div>)}</div>
      <p>禁用账号与运行态规则分别统计，可能重合。活跃指标为滚动 24 小时。</p>
      <button disabled={busy} onClick={() => void run(async () => setSnapshot((await api.http.fresh<DTO>("/api/v1/dashboard")).data.s5a9))}>刷新概览</button></div>}
    {(props.section === "mail" || props.section === "quests") && <div className="glass content-panel"><h3>{props.section === "quests" ? "任务词典" : "物品词典"}</h3>
      <form onSubmit={e => { e.preventDefault(); void run(() => search()); }} className="field-grid">
        {field("名称或 ID", <input value={keyword} onChange={e => setKeyword(e.target.value)} />)}<button disabled={busy} type="submit">搜索</button></form>
      <div className="table-scroll"><table><thead><tr><th>ID</th><th>名称</th><th>等级</th><th>类型</th><th /></tr></thead><tbody>{rows.map(row => <tr key={row.id}><td>{row.id}</td><td>{row.name}</td><td>{row.minLevel}</td><td>{row.grade || row.kind}</td><td>{props.section === "mail" && <button onClick={() => setItemId(String(row.id))}>选择</button>}</td></tr>)}</tbody></table></div>
      {next && <button disabled={busy} onClick={() => void run(() => search(true))}>加载更多</button>}
    </div>}
    {props.section === "mail" && (features["s5a9.mail"] || features["s5a9.direct"]) && <form className="glass content-panel" onSubmit={e => { e.preventDefault(); void run(previewGrant); }}>
      <h3>发放给 {props.character.id ? `${props.character.name}（${props.character.id}）` : "所选角色"}</h3>
      <p>每次确认一个角色、一个发放项目。物品与金币分封；物品邮件正文由游戏生成，金币邮件可填写文字。</p>
      <div className="field-grid">{field("发放方式", <select aria-label="发放方式" value={delivery} onChange={e => setDelivery(e.target.value)}>
        {features["s5a9.mail"] && <><option value="mail-item">物品邮件</option><option value="mail-gold">金币邮件</option></>}{features["s5a9.direct"] && <option value="direct-item">直接入包</option>}</select>)}
        {delivery === "mail-gold" ? <>{field("金币", <input type="number" min={1} max={2000000000} value={gold} onChange={e => setGold(Number(e.target.value))} />)}{field("邮件文字（最多 60 字）", <input maxLength={60} value={text} onChange={e => setText(e.target.value)} />)}</> : <>
          {field("物品 ID", <input required inputMode="numeric" pattern="[1-9][0-9]*" value={itemId} onChange={e => setItemId(e.target.value)} />)}
          {field("数量", <input type="number" min={1} max={99999} value={count} onChange={e => setCount(Number(e.target.value))} />)}
          {field("强化", <input type="number" min={0} max={31} value={upgrade} onChange={e => setUpgrade(Number(e.target.value))} />)}
          {field("锻造", <input type="number" min={0} max={99} value={refine} onChange={e => setRefine(Number(e.target.value))} />)}
        </>}
      </div>{delivery === "direct-item" && <label><input type="checkbox" checked={returnFirst} onChange={e => setReturnFirst(e.target.checked)} />角色在游戏中时，先小退到选角再发放</label>}
      <div className="form-footer"><button type="button" onClick={props.openCharacterPicker}>选择角色</button><button className="primary" disabled={busy || !!pending || !props.character.id}>预览发放</button></div>
    </form>}
    {(props.section === "gm" || props.section === "anti-cheat") && <>
      {features["s5a9.accounts"] && <div className="glass content-panel"><h3>账号操作</h3><div className="field-grid">
        {field("账号", <input value={account} onChange={e => setAccount(e.target.value)} />)}{field("新密码", <input type="password" autoComplete="new-password" value={password} onChange={e => setPassword(e.target.value)} />)}</div>
        <div className="form-footer"><button disabled={busy || !!pending || !account || !password} onClick={() => void run(async () => { const a = (await api.http.fresh<DTO>(`/api/v1/accounts/${segment(account)}`)).data; begin(`/api/v1/accounts/${segment(account)}/password`, { password, revision: Number(a.revision), confirm: true }, `修改账号 ${account} 的密码`, true); })}>确认改密</button>
          <button disabled={busy || !!pending || !account} onClick={() => begin(`/api/v1/accounts/${segment(account)}/disconnect`, { confirm: true }, `断开账号 ${account} 的连接`)}>踢下线</button>
          <button disabled={busy || !!pending || !account} onClick={() => begin(`/api/v1/accounts/${segment(account)}/kick`, { confirm: true }, `将账号 ${account} 退回选角`)}>小退到选角</button></div></div>}
      {features["s5a9.bans"] && <div className="glass content-panel"><h3>运行态封禁</h3><div className="field-grid">
        {field("目标类型", <select aria-label="目标类型" value={banKind} onChange={e => setBanKind(e.target.value)}><option value="account">账号</option><option value="ip">IP</option><option value="cidr">网段</option></select>)}
        {field("封禁目标", <input value={banTarget} onChange={e => setBanTarget(e.target.value)} placeholder={account} />)}{field("原因", <input maxLength={1000} value={reason} onChange={e => setReason(e.target.value)} />)}</div>
        <div className="form-footer">{["ban", "unban"].map(action => <button key={action} disabled={busy || !!pending || !(banTarget || account)} onClick={() => begin("/api/v1/security/bans", {kind: banKind, target: banTarget || account, action, reason, confirm: true}, `${action === "ban" ? "封禁" : "解封"} ${banTarget || account}`)}>{action === "ban" ? "永久封禁" : "解除封禁"}</button>)}
          <button disabled={busy} onClick={() => void run(async () => setBans((await api.http.fresh<DTO>("/api/v1/security/bans")).data))}>刷新名单</button></div>
        <p>解封仅撤销对应的运行态规则，账号仍可能受到持久禁用或其他 IP / 网段规则限制。</p>
        <div className="table-scroll"><table><thead><tr><th>类型</th><th>目标</th><th>原因</th></tr></thead><tbody>{["accounts", "ips", "cidrs"].flatMap(kind => (bans?.[kind] || []).map((row: DTO) => <tr key={`${kind}/${row.target}`}><td>{kind === "accounts" ? "账号" : kind === "ips" ? "IP" : "网段"}</td><td>{row.target}</td><td>{row.reason}</td></tr>))}</tbody></table></div>
      </div>}
      <div className="glass content-panel"><h3>最近操作审计</h3><button disabled={busy} onClick={() => void run(refreshAudit)}>刷新审计</button><div className="table-scroll"><table><thead><tr><th>时间</th><th>操作</th><th>目标</th><th>结果</th></tr></thead><tbody>{audit.map((row, i) => <tr key={i}><td>{row.time}</td><td>{row.action}</td><td>{row.target}</td><td>{row.ok ? "成功" : "失败"} · {row.result}</td></tr>)}</tbody></table></div></div>
    </>}
    {props.section === "settings" && features["s5a9.broadcast"] && <div className="glass content-panel"><h3>游戏内公告与广播</h3><div className="field-grid">
      {field("显示方式", <select aria-label="显示方式" value={style} onChange={e => setStyle(e.target.value)}><option value="both">聊天与喇叭</option><option value="system">系统聊天</option><option value="megaphone">GM 喇叭</option><option value="popup">弹窗</option></select>)}
      {field("发送者", <input value={sender} onChange={e => setSender(e.target.value)} />)}{field("弹窗标题", <input value={title} onChange={e => setTitle(e.target.value)} />)}
      {field("正文（UTF-8 最多 600 字节）", <textarea value={message} onChange={e => setMessage(e.target.value)} />)}</div><div className="form-footer">
        <button disabled={busy || !!pending || !message.trim()} onClick={() => begin("/api/v1/broadcast", {style, message, sender, title, confirm: true}, `向在线玩家广播：${message}`)}>预览广播</button>
        <button disabled={busy || !!pending || !message.trim()} onClick={() => begin("/api/v1/notice", {text: message, confirm: true}, `发送系统公告（固定标题“系统公告”）：${message}`)}>预览系统公告</button>
      </div></div>}
    {["inventory", "activities", "benefits", "system"].includes(props.section) && <div className="glass content-panel"><p>当前后端尚未开放此功能。</p></div>}
  </div>;
}
