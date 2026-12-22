import { ChevronDown, Coins, Mail, MailPlus, PackageOpen, PanelRightClose, Plus, Send, Star, Trash2, UsersRound } from "lucide-react";
import { canEnhanceAttachment, canForgeAttachment } from "../item-picker";
import { IconButton } from "../ui";
import { grade, ItemIcon } from "./ItemIcon";
import { ItemTrigger, Quantity } from "./Item";
import {
  breakdown, mailPlan, mailSlots, maxQuantity, slotsPerMail, slotUsage, stats, upgradeLabel,
  type CatalogItem, type Line, type Recipient, type Shortcuts, type Upgrade,
} from "./model";

export type Delivery = { multi: boolean; lines: Line[]; targets: Recipient[]; subject: string; body: string; gold: number };
export type BasketTab = "draft" | "favorites" | "recent";
type BasketProps = Delivery & {
  items: CatalogItem[];
  disabled: boolean;
  current?: () => void;
  add: (line: Line) => void;
  edit: (id: number, count: number, upgrade?: Upgrade) => void;
  pick: () => void;
  setSubject: (v: string) => void;
  setBody: (v: string) => void;
  setGold: (v: number) => void;
  send: () => void;
  close?: () => void;
  shortcuts: Shortcuts;
  favorite: (id: number) => void;
  tab: BasketTab;
  setTab: (tab: BasketTab) => void;
};

function SlotMeter({ lines, index, numbered }: { lines: Line[]; index: number; numbered: boolean }) {
  const slots = mailSlots(lines, index);
  const envelope = "第 " + (index + 1) + " 封";
  return <div className="ci-envelope-row">
    {numbered && <span>{envelope}</span>}
    <div className="ci-meter" role="img" aria-label={envelope + "已占 " + slots.length + " / " + slotsPerMail + " 槽位"}>
      {Array.from({ length: slotsPerMail }, (_, i) => {
        const slot = slots[i];
        return slot
          ? <span key={i} title={slot.item.name + " × " + slot.count}><ItemIcon item={slot.item} /></span>
          : <span key={i} className="ci-vacant">{i + 1}</span>;
      })}
    </div>
  </div>;
}

function Plan({ lines, targets, body, gold, multi }: Delivery) {
  const { slots, mails } = mailPlan(lines, gold > 0 || !!body.trim());
  if (!multi) return <div className="ci-plan" aria-live="polite">
    <p>每人 {slots || mails} 封邮件 · 每个附件单独一封</p>
    {gold > 0 && <small>金币仅随第一封</small>}
  </div>;
  const multiple = targets.length > 1;
  const total = "共 " + mails * targets.length + " 封邮件";
  const perPerson = "每人 " + mails + " 封";
  return <div className="ci-plan" aria-live="polite">
    {mails > 1
      ? <p>{multiple ? "每人" : "共"} {slots} 个附件槽位 · <strong>自动拆为 {mails} 封邮件</strong>（{breakdown(slots, slotsPerMail)} 槽）</p>
      : <p>已占 {slots} / {slotsPerMail} 槽位 · <strong>{targets.length === 1 ? total : perPerson}</strong>
        {multiple && <> · <strong>{total}</strong></>}</p>}
    <SlotMeter lines={lines} index={0} numbered={mails > 1} />
    {mails > 2 && <div className="ci-omitted">另有 {mails - 2} 封已满</div>}
    {mails > 1 && <SlotMeter lines={lines} index={mails - 1} numbered />}
    {mails > 1 && multiple && <p>{perPerson} · <strong>{total}</strong></p>}
    <small>每封最多 {slotsPerMail} 个附件槽位{gold > 0 && "，金币随首封"}</small>
  </div>;
}

function EquipmentOptions({ item, value, change }: {
  item: CatalogItem; value: Upgrade; change: (u: Upgrade) => void;
}) {
  return <div className="ci-upgrade">
    <select aria-label={item.name + "强化或增幅"} value={value.stat ? "增幅" : "强化"}
      onChange={e => change({ ...value, stat: e.target.value === "增幅" ? stats[0] : undefined })}>
      <option>强化</option><option>增幅</option>
    </select>
    <select aria-label={item.name + "等级"} value={value.level} onChange={e => change({ ...value, level: Number(e.target.value) })}>
      {Array.from({ length: 32 }, (_, i) => <option value={i} key={i}>+{i}</option>)}
    </select>
    {value.stat && <select aria-label={item.name + "增幅属性"} value={value.stat}
      onChange={e => change({ ...value, stat: e.target.value as Upgrade["stat"] })}>
      {stats.map(stat => <option key={stat}>{stat}</option>)}
    </select>}
    {canForgeAttachment(item) && <label>锻造 <select aria-label={item.name + "锻造等级"} value={value.forge || 0}
      onChange={e => change({ ...value, forge: Number(e.target.value) })}>
      {Array.from({ length: 9 }, (_, i) => <option value={i} key={i}>{i}</option>)}
    </select></label>}
  </div>;
}

function SavedItems({ items, tab, shortcuts, favorite, add }: BasketProps) {
  const ids = tab === "recent" ? shortcuts.recent.map(r => r.id) : shortcuts.favorites;
  const list = ids.map(id => items.find(i => i.id === id)).filter((i): i is CatalogItem => !!i);
  if (!list.length) return <div className="ci-empty"><Star size={25} />
    <p>{tab === "recent" ? "直发成功后，最近发放的物品会显示在这里" : "点击物品旁的星标即可收藏"}</p>
  </div>;
  return list.map(item => {
    const grant = tab === "recent" ? shortcuts.recent.find(r => r.id === item.id) : undefined;
    return <div className="ci-line" key={item.id} style={grade(item)}>
      <div>
        <ItemTrigger item={item}><span><strong>{item.name}</strong>
          <small>{grant ? new Date(grant.time).toLocaleDateString() + " ×" + grant.count + " " + upgradeLabel(grant.upgrade) : item.attachLabel}</small>
        </span></ItemTrigger>
        {tab === "favorites" && <IconButton label={"取消收藏 " + item.name} onClick={() => favorite(item.id)}>
          <Star fill="currentColor" color="var(--grade-4)" size={14} />
        </IconButton>}
        <button className="ci-add" onClick={() => add({ item, count: grant?.count ?? 1, upgrade: grant?.upgrade })}>
          <Plus size={14} />添加
        </button>
      </div>
    </div>;
  });
}

export function Basket(props: BasketProps) {
  const { lines, targets, edit, subject, body, gold, setGold, setSubject, setBody, pick, send, close, shortcuts, tab, setTab } = props;
  const names = targets.map(r => r.name).join("、");
  const options: [BasketTab, string, number][] = [
    ["draft", "待发附件", lines.length], ["favorites", "常用收藏", shortcuts.favorites.length],
    ["recent", "最近发放", shortcuts.recent.length],
  ];
  return <section className="ci-basket" aria-label="待发邮件篮">
    {close && <header><MailPlus size={19} /><h2>写一封邮件</h2><span>系统邮件</span>
      <IconButton label="折叠待发篮" onClick={close}><PanelRightClose size={16} /></IconButton>
    </header>}
    <div className="ci-composer">
      <button className="ci-target" type="button" aria-label="选择收件人" onClick={pick}>
        <UsersRound size={16} /><span>收件角色</span>
        <strong title={names}>{names || "选择收件人"}</strong>
        {targets.length > 1 && <span>{targets.length} 人</span>}<ChevronDown size={14} />
      </button>
      {props.current && <button type="button" className="text-button" onClick={props.current}>仅发给当前角色</button>}
      <label>邮件标题<input aria-label="邮件标题" maxLength={80} placeholder="填写邮件标题" value={subject}
        onChange={e => setSubject(e.target.value)} /></label>
      <label>邮件正文<textarea aria-label="邮件正文" rows={1} maxLength={500}
        placeholder="给冒险家留言（选填）" value={body} onChange={e => setBody(e.target.value)} /></label>
    </div>
    <nav className="ci-basket-tabs" aria-label="附件来源">
      {options.map(([key, label, count]) => <button key={key} aria-pressed={key === tab} onClick={() => setTab(key)}>
        {label}<span>{count}{key === "draft" && " 种"}</span>
      </button>)}
    </nav>
    <div className="ci-attachments" key={tab}>
      {tab !== "draft" ? <SavedItems {...props} /> : !lines.length ? <div className="ci-empty">
        <div className="ci-envelope"><PackageOpen size={39} /><Mail size={18} /></div>
        <h3>还没有待发物品</h3>
        <p>点击物品旁的「添加」放入附件</p>
      </div> : lines.map(line => {
        const { item, count, upgrade } = line;
        return <div className="ci-line" key={item.id} style={grade(item)}>
          <div><ItemTrigger item={item}><span><strong>{item.name}</strong>
            <small>{item.expired ? "已过期" : item.attachLabel}</small>
          </span></ItemTrigger>
            <Quantity name={"待发 " + item.name} value={count} set={n => edit(item.id, n)} />
            <IconButton label={"移除 " + item.name} onClick={() => edit(item.id, 0)}><Trash2 size={14} /></IconButton>
          </div>
          {canEnhanceAttachment(item) && <EquipmentOptions item={item} value={upgrade ?? { level: 0 }}
            change={u => edit(item.id, count, u)} />}
          <p className="ci-usage">{slotUsage(line)}</p>
        </div>;
      })}
    </div>
    <footer>
      <label className="ci-gold"><Coins size={15} />每个角色金币
        <input aria-label="每个角色金币" inputMode="numeric" value={gold} onFocus={e => e.target.select()}
          onChange={e => { if (/^\d*$/.test(e.target.value)) setGold(Math.min(maxQuantity, Number(e.target.value))); }} />
      </label>
      <Plan {...props} />
      <button className="primary" disabled={props.disabled || !targets.length || (!lines.length && !body.trim() && !gold) || !subject.trim()} onClick={send}>
        <Send size={16} />{targets.length ? "发送给 " + targets.length + " 个角色" : "请先选择收件人"}
      </button>
    </footer>
  </section>;
}
