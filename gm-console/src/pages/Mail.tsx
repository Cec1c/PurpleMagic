import { useEnterMotion } from "../motion";
import { useState, useEffect, useRef } from "react";
import { Send, ShoppingBasket, Mail as MailIcon, Trash2, History, Coins } from "lucide-react";
import { useLive } from "../api/context";
import { LoadMore, TaskDetail } from "../api/controls";
import type { DTO } from "../api/model";
import { catalogPage } from "../api/catalog";
import { resolveRecipients } from "../domain";
import { Tabs, Pill, Modal, CheckBox, Empty, toggle, number, timestamp, type PageProps } from "../ui";
import { PlayerPicker } from "./Players";
import { UnifiedItemCatalog } from "../catalog/UnifiedItemCatalog";
import { ItemIcon } from "../catalog/ItemIcon";
import { Basket, type BasketTab } from "../catalog/Basket";
import { attachment, maxQuantity, stats, type CatalogItem, type Line, type Shortcuts, type Upgrade } from "../catalog/model";

const narrowQuery = "(max-width: 1149px)";
function readShortcuts(key: string): Shortcuts {
  try {
    const value = JSON.parse(localStorage.getItem(key) || "{}");
    if (Array.isArray(value.favorites) && Array.isArray(value.recent)) return {
      favorites: value.favorites.filter(Number.isSafeInteger).slice(0, 50),
      recent: value.recent.filter((r: DTO) => r && Number.isSafeInteger(r.id) && r.count > 0 && Number.isSafeInteger(r.count)).slice(0, 20),
    };
  } catch { /* Private browsing can disable storage. */ }
  return { favorites: [], recent: [] };
}

export function MailPage({
  state,
  character,
  selection,
  setSelection,
  request,
  openCharacterPicker,
  mailComposeTick, chooseCatalogCharacter, compact, toggleDensity, prefill, clearPrefill, notify,
}: PageProps) {
  const live = useLive();
  const [taskId, setTaskId] = useState("");
  const [tab, setTab] = useState<"compose" | "inbox" | "history">("compose"),
    [picker, setPicker] = useState(false),
    [title, setTitle] = useState("冒险补给"),
    [body, setBody] = useState("祝各位勇士冒险愉快！"),
    [gold, setGold] = useState(0),
    [lines, setLines] = useState<Line[]>(() => prefill ? [prefill] : []),
    [narrow, setNarrow] = useState(() => typeof matchMedia !== "undefined" && matchMedia(narrowQuery).matches),
    [open, setOpen] = useState(!narrow || !!prefill),
    [basketTab, setBasketTab] = useState<BasketTab>("draft"),
    [checked, setChecked] = useState<string[]>([]),
    [viewMail, setViewMail] = useState("");
  useEffect(() => {
    if (mailComposeTick) setTab("compose");
  }, [mailComposeTick]);
  useEffect(() => {
    setChecked([]);
    setViewMail("");
  }, [character.id]);
  useEffect(() => {
    if (!live || tab === "compose") return;
    if (tab === "inbox" && !character.id) return;
    void live.guard(() => tab === "inbox" ? live.mailbox() : live.tasks());
    return () => live.cancelScope(tab === "inbox" ? "mailbox" : "tasks");
  }, [live, tab, character.id]);
  const recipients = resolveRecipients(state, selection),
    mails = state.mails.filter((m) => m.characterId === character.id),
    opened = mails.find((m) => m.id === viewMail);
  useEffect(() => {
    if (live && viewMail) void live.guard(() => live.mail(viewMail));
  }, [live, viewMail]);
  const motion = useEnterMotion(tab);
  const key = "gm-items-v1-" + live?.http.pvfChecksum;
  const [shortcuts, setShortcuts] = useState(() => readShortcuts(key));
  const [saved, setSaved] = useState<CatalogItem[]>([]);
  const cartButton = useRef<HTMLButtonElement>(null);
  const pendingDraft = useRef<string>("");
  const features = state.api?.features || {};
  const writable = !!live && !!features["mail.write"] && !state.api?.busy;
  const directReceipts: DTO[] = state.api?.resources.directReceipts?.rows || [];
  useEffect(() => { if (prefill) clearPrefill?.(); }, [prefill]);
  useEffect(() => {
    const media = matchMedia(narrowQuery);
    function resize() { setNarrow(media.matches); setOpen(!media.matches); }
    media.addEventListener("change", resize);
    return () => media.removeEventListener("change", resize);
  }, []);
  useEffect(() => {
    try { localStorage.setItem(key, JSON.stringify(shortcuts)); } catch { /* Use memory only. */ }
  }, [shortcuts, key]);
  useEffect(() => {
    if (!live || basketTab === "draft" || !open) return;
    const abort = new AbortController();
    const ids = basketTab === "favorites" ? shortcuts.favorites : shortcuts.recent.map(r => r.id);
    setSaved([]);
    async function load() {
      for (let i = 0; i < ids.length && !abort.signal.aborted; i += 4) {
        const rows = await Promise.all(ids.slice(i, i + 4).map(id =>
          catalogPage(live!, "q=" + id + "&limit=1", abort.signal).then(v => v.items).catch(() => [])));
        if (!abort.signal.aborted) setSaved(prev => [...prev, ...rows.flat().filter(item => !item.invalid)]);
      }
    }
    void load();
    return () => abort.abort();
  }, [live, basketTab, open, shortcuts]);
  useEffect(() => {
    if (!live) return;
    live.onMailDelivered = p => {
      if (!p.mail) return;
      const time = Date.now();
      const added = p.mail.items.map(i => ({ id: Number(i.id), count: i.count, time,
        upgrade: i.enhance || i.forge || i.amplifyType ? { level: i.enhance, forge: i.forge, stat: stats[(i.amplifyType || 0) - 1] } : undefined }));
      setShortcuts(prev => ({ ...prev, recent: [...added, ...prev.recent.filter(r => !added.some(a => a.id === r.id))].slice(0, 20) }));
      if (pendingDraft.current === p.id && !p.mail.quick && JSON.stringify(lines.map(attachment)) === JSON.stringify(p.mail.items)
          && gold === p.steps[0].body.gold) {
        setLines([]); setGold(0);
        if (narrow) setOpen(false);
      }
    };
    return () => { live.onMailDelivered = undefined; };
  }, [live, lines, gold, narrow]);
  function favorite(id: number) {
    const ids = shortcuts.favorites;
    if (!ids.includes(id) && ids.length >= 50) return notify("已收藏 50 件，请先取消部分收藏");
    setShortcuts({ ...shortcuts, favorites: ids.includes(id) ? ids.filter(v => v !== id) : [id, ...ids] });
  }
  function edit(id: number, count: number, upgrade?: Upgrade) {
    setLines(prev => count === 0 ? prev.filter(l => l.item.id !== id)
      : prev.map(l => l.item.id === id ? { ...l, count, upgrade: upgrade ?? l.upgrade } : l));
  }
  function add(line: Line) {
    const existing = lines.find(l => l.item.id === line.item.id);
    if (existing) {
      const total = existing.count + line.count;
      if (total > maxQuantity) return notify("合计数量超出上限，请减少数量");
      edit(line.item.id, total);
    } else setLines(prev => [...prev, line]);
    setBasketTab("draft");
    if (narrow && !open) notify("已加入待发篮 · " + line.item.name);
    else setOpen(true);
  }
  function prepare(quick?: Line, id?: string) {
    if (!live || !writable) return;
    const selected = id ? { accounts: [], characters: [id] } : selection;
    if (narrow) setOpen(false);
    void live.guard(async () => {
      const pending = await live.prepare({
        kind: "mail", quick: !!quick, recipients: id ? [id] : recipients,
        title: quick ? "冒险补给" : title, body: quick ? "" : body, gold: quick ? 0 : gold,
        items: (quick ? [quick] : lines).map(attachment),
      }, selected);
      if (pending && !quick) pendingDraft.current = pending.id;
    });
  }
  const targets = state.characters.filter(c => recipients.includes(c.id));
  const basket = <Basket lines={lines} targets={targets} subject={title} setSubject={setTitle}
    body={body} gold={gold} setGold={setGold} setBody={setBody} disabled={!writable}
    multi={!!features["mail.direct"] && !!features["mail.multiAttachment"]}
    current={character.id && (recipients.length !== 1 || recipients[0] !== character.id)
      ? () => setSelection({ accounts: [], characters: [character.id] }) : undefined}
    tab={basketTab} setTab={setBasketTab} items={saved} edit={edit} add={add} shortcuts={shortcuts}
    favorite={favorite} pick={() => setPicker(true)} send={() => prepare()}
    close={narrow ? undefined : () => { setOpen(false); cartButton.current?.focus(); }} />;
  return (
    <div ref={motion} className="motion-section">
      <div className="ci-cart-header"><div className="section-tabs">
        <Tabs
          label="邮件工作区"
          items={[
            { id: "compose", label: "发送邮件" },
            { id: "inbox", label: `角色邮箱 (${mails.length})` },
            { id: "history", label: "发放记录" },
          ]}
          value={tab}
          onChange={value => { live?.navigate("mail", true); setTab(value); }}
        />
      </div>
      {tab === "compose" && <button ref={cartButton} className="ci-toggle-cart" aria-expanded={open}
        onClick={() => setOpen(!open)}><ShoppingBasket size={16} />待发篮<b>{lines.length}</b></button>}</div>
      {tab === "compose" ? (
        <div className={"ci-workspace" + (open ? "" : " is-collapsed")}>
          <UnifiedItemCatalog recipient={character.id ? character : undefined} compact={compact}
            toggleDensity={toggleDensity} shortcuts={shortcuts} favorite={favorite} add={add} writable={writable}
            chooseCharacter={after => chooseCatalogCharacter?.(after)}
            quick={line => character.id ? prepare(line, character.id) : chooseCatalogCharacter?.(id => prepare(line, id))} />
          {!narrow && <div className="ci-dock" inert={!open}><aside className="ci-side glass">{basket}</aside></div>}
          {narrow && <button className="ci-mobile-cart primary" onClick={() => setOpen(true)}>
            <ShoppingBasket size={16} />待发篮 · {lines.length} 种物品
          </button>}
          {open && narrow && !picker && <Modal title="待发邮件篮" onClose={() => setOpen(false)}>{basket}</Modal>}
        </div>
      ) : tab === "inbox" ? (
        !character.id ? (
          <div className="glass content-panel empty-character-panel">
            <Empty
              title="选择一位角色查看邮箱"
              detail="发送系统邮件无需预选单角色；查看角色收件箱请先选择目标角色"
            />
            {openCharacterPicker && (
              <div className="empty-character-actions">
                <button className="primary" onClick={openCharacterPicker}>
                  搜索并选择角色 (Ctrl+K)
                </button>
              </div>
            )}
          </div>
        ) : (
        <div className="table-panel glass">
          <div className="panel-heading">
            <h2>{character.name} 的邮箱</h2>
            <button
              className="danger-button"
              disabled={!checked.length || !features["mailbox.write"]}
              onClick={() => request({ kind: "delete-mail", ids: checked })}
            >
              <Trash2 size={15} />
              删除选中
            </button>
          </div>
          <div className="table-scroll">
            <table>
              <thead>
                <tr>
                  <th className="check-cell">
                    <CheckBox
                      label="全选邮件"
                      checked={
                        mails.length > 0 &&
                        mails.every((m) => checked.includes(m.id))
                      }
                      onChange={() =>
                        setChecked(
                          mails.every((m) => checked.includes(m.id))
                            ? []
                            : mails.map((m) => m.id),
                        )
                      }
                    />
                  </th>
                  <th>邮件</th>
                  <th>附件 / 金币</th>
                  <th>领取状态</th>
                  <th>收到时间</th>
                </tr>
              </thead>
              <tbody>
                {mails.map((m) => (
                  <tr key={m.id}>
                    <td>
                      <CheckBox
                        label={`选择邮件 ${m.title}`}
                        checked={checked.includes(m.id)}
                        onChange={() => setChecked(toggle(checked, m.id))}
                      />
                    </td>
                    <td>
                      <button
                        className="text-button"
                        onClick={() => setViewMail(m.id)}
                      >
                        <MailIcon size={16} />
                        {m.title}
                      </button>
                      <small className="cell-meta">{m.sender}</small>
                    </td>
                    <td>
                      {live ? "查看附件" : `${m.items.length} 件`} ·{" "}
                      {number(m.gold)} 金币
                    </td>
                    <td>
                      <Pill tone={m.claimed ? "neutral" : "cyan"}>
                        {m.claimed ? "已领取" : "未领取"}
                      </Pill>
                    </td>
                    <td className="muted">{timestamp(m.createdAt)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {!mails.length && <Empty title="邮箱暂无邮件" />}
        </div>
        )
      ) : (
        <div className="glass content-panel">
          <h2>
            <History size={19} />
            发放记录
          </h2>
          <div className="activity-list">
            {directReceipts.map(r => <div key={r.id}>
              <div><strong>{r.summary}</strong><small>{r.target} · 本次会话直发</small>
                <span className="ci-receipt">{r.items.map((i: DTO) => <span className="ci-receipt" key={i.id}>
                  <ItemIcon id={i.id} iconKey={i.iconKey} rarity={i.rarity} />{i.name} × {i.count}
                </span>)}</span>
                <details><summary>投递回执</summary>{r.results.map((v: DTO) => <p key={v.id}>
                  {v.id} · 已发 {v.sent}/{v.total} · {v.results?.map((row: DTO) => "角色 " + row.characterId + " 邮件 " + row.mailIds?.join(", ")).join("、")}
                </p>)}</details>
              </div><time>{timestamp(r.at)}</time>
            </div>)}
            {state.receipts
              .filter((r) => r.kind === "mail" || r.kind.startsWith("benefit"))
              .map((r) => (
                <div key={r.id}>
                  <span className="activity-icon">
                    {r.details?.reward?.attachments?.[0] ? <ItemIcon id={r.details.reward.attachments[0].itemId} /> : <Send size={16} />}
                  </span>
                  <div>
                    {live ? (
                      <button
                        className="text-button"
                        onClick={() => setTaskId(r.id)}
                      >
                        {r.summary}
                      </button>
                    ) : (
                      <strong>{r.summary}</strong>
                    )}
                    <small>{r.target}</small>
                  </div>
                  <time>{timestamp(r.at)}</time>
                </div>
              ))}
          </div>
          {!directReceipts.length && !state.receipts.some(
            (r) => r.kind === "mail" || r.kind.startsWith("benefit"),
          ) && (
            <Empty
              title="尚无发放记录"
              detail="完成一次发送后，结果会显示在这里"
            />
          )}
        </div>
      )}
      <LoadMore
        show={
          tab === "inbox"
            ? !!state.api?.mailNext
            : tab === "history"
              ? !!state.api?.taskNext
              : false
        }
        onClick={() =>
          void live?.guard(() =>
            tab === "inbox"
              ? live.mailbox(true)
              : tab === "history"
                ? live.tasks(true)
                : Promise.resolve(),
          )
        }
      />
      {picker && (
        <Modal
          title="选择收件账号与角色"
          wide
          onClose={() => setPicker(false)}
          footer={
            <button className="primary" onClick={() => setPicker(false)}>
              使用 {recipients.length} 个角色
            </button>
          }
        >
          <PlayerPicker
            state={state}
            selection={selection}
            setSelection={setSelection}
          />
        </Modal>
      )}
      {live && taskId && (
        <TaskDetail
          id={taskId}
          onClose={() => setTaskId("")}
          request={request}
        />
      )}
      {opened && (
        <Modal title={opened.title} onClose={() => setViewMail("")}>
          <p className="muted">
            {opened.sender} · {timestamp(opened.createdAt)}
          </p>
          <p className="mail-body">{opened.body}</p>
          <div className="attachment-list">
            {opened.items.map((i, n) => (
              <div key={n}>
                <ItemIcon id={i.id} />
                <span>{i.name}</span>
                <b>× {number(i.count)}</b>
              </div>
            ))}
            <div>
              <Coins size={18} />
              <span>金币</span>
              <b>{number(opened.gold)}</b>
            </div>
          </div>
        </Modal>
      )}
    </div>
  );
}
