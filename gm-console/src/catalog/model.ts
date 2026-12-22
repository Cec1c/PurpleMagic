import type { Attachment, ItemExpiration } from "../domain";
import { itemExpirationLabel } from "../item-expiration";

export type CatalogItem = {
  id: number;
  name: string;
  primaryCategory: string;
  subCategory: string;
  subCategoryLabel: string;
  rarity: number;
  level: number;
  usableJobs: string[];
  attachType: string;
  attachLabel: string;
  stackLimit: number;
  expired: boolean;
  iconKey: string;
  kind: string;
  subtype: string;
  invalid: boolean;
  expiration?: ItemExpiration;
};

export type Recipient = { name: string; jobCode?: string; level: number };
export type Filters = {
  q: string;
  category: string;
  sub: string;
  min: string;
  max: string;
  job: string;
  match: boolean;
  grades: number[];
  bindings: string[];
  stack: "all" | "stackable" | "single";
  hideExpired: boolean;
};

export const initialFilters: Filters = {
  q: "", category: "equipment", sub: "", min: "", max: "", job: "",
  match: false, grades: [], bindings: [], stack: "all", hideExpired: true,
};

export function toggle<T>(values: T[], value: T) {
  return values.includes(value) ? values.filter(v => v !== value) : [...values, value];
}

export function changeCategory(f: Filters, category: string): Filters {
  // Keep cross-category criteria consistent with the counts in the sidebar.
  return { ...initialFilters, category, q: f.q, grades: f.grades, bindings: f.bindings, stack: f.stack, hideExpired: f.hideExpired };
}

export const stats = ["体力", "精神", "力量", "智力"] as const;
export type Upgrade = { level: number; forge?: number; stat?: (typeof stats)[number] };
export type Recent = { id: number; count: number; time: number; upgrade?: Upgrade };
export type Shortcuts = { favorites: number[]; recent: Recent[] };
export type Order = "mix" | "level" | "id" | "grade";

export const maxQuantity = 2147483647;
export const slotsPerMail = 10;
export type Line = { item: CatalogItem; count: number; upgrade?: Upgrade };

export function upgradeLabel(upgrade?: Upgrade) {
  if (!upgrade) return "";
  return (upgrade.stat ? "增幅 · " + upgrade.stat : "强化") + " +" + upgrade.level;
}

export function duration(item: CatalogItem) {
  return item.expired ? "已过期" : itemExpirationLabel(item.expiration);
}

function slotLimit(limit: number) {
  return limit > 1 ? limit : 1;
}

export function stackLabel(limit: number) {
  if (limit === maxQuantity) return "无限堆叠";
  return slotLimit(limit) === 1 ? "不可堆叠" : "单格上限 " + limit.toLocaleString("zh-CN");
}

// Keep the breakdown constant-sized even at the maximum quantity.
export function breakdown(count: number, limit: number) {
  const full = Math.floor(count / limit), rest = count % limit;
  if (!full) return String(rest);
  return String(limit) + (full > 1 ? " × " + full : "") + (rest ? " + " + rest : "");
}

export function slotCount({ item, count }: Line) {
  return Math.ceil(count / slotLimit(item.stackLimit));
}

export function slotUsage(line: Line) {
  const limit = slotLimit(line.item.stackLimit);
  const parts = limit > 1 && line.count > limit ? "（" + breakdown(line.count, limit) + "）" : "";
  return stackLabel(limit) + " · 占 " + slotCount(line) + " 个附件槽位" + parts;
}

export function mailPlan(lines: Line[], hasContent = false) {
  const slots = lines.reduce((sum, line) => sum + slotCount(line), 0);
  return { slots, mails: Math.ceil(slots / slotsPerMail) || Number(hasContent) };
}

// Only materialize the requested envelope, skipping preceding stacks arithmetically.
export function mailSlots(lines: Line[], index: number) {
  const slots: Line[] = [];
  let skip = index * slotsPerMail;
  for (const line of lines) {
    const size = slotCount(line);
    if (skip >= size) { skip -= size; continue; }
    const limit = slotLimit(line.item.stackLimit);
    for (let i = skip; i < size && slots.length < slotsPerMail; i++) {
      slots.push({ ...line, count: Math.min(limit, line.count - i * limit) });
    }
    if (slots.length === slotsPerMail) break;
    skip = 0;
  }
  return slots;
}

export function attachment({ item, count, upgrade }: Line): Attachment {
  return {
    id: String(item.id), name: item.name, count, kind: item.kind, subtype: item.subtype,
    stackLimit: item.stackLimit, expiration: item.expiration, rarity: item.rarity, iconKey: item.iconKey,
    enhance: upgrade?.level ?? 0, forge: upgrade?.forge ?? 0,
    amplifyType: upgrade?.stat ? stats.indexOf(upgrade.stat) + 1 : 0,
  };
}

export const categories = Object.entries({
  all: "全部物品", equipment: "装备", consumable: "消耗品", material: "材料", box: "礼盒与礼包",
  enchant: "徽章与附魔", profession: "副职业与配方", avatar: "时装与外观", pet: "宠物与装备", other: "任务及其他",
}).map(([id, label]) => ({ id, label }));
export const bindings: Record<string, string> = {
  trade: "无法交易", account: "账号绑定", free: "可交易", sealing: "封装可交易",
  trade_delete: "不可交易(删)", trade_limit: "可交易1次", sealing_trade: "受限封装", unknown: "未标注",
};
export const subLabels: Record<string, string> = {
  weapon:"武器", armor:"防具", jewelry:"首饰", special:"特殊装备", title:"称号",
  use:"恢复与功能", throw:"投掷道具", upgrade:"强化与调整", effect:"增益与特效", contract:"契约",
  material:"普通材料", box:"普通礼盒", selection:"自选礼盒", random:"随机礼盒", package:"商城礼包", legacy:"袖珍罐",
  card:"附魔卡片", orb:"附魔宝珠", emblem:"装扮徽章", auto:"自动附魔", gem:"守护珠",
  recipe:"设计图与配方", ingredient:"副职业材料", potion:"副职业消耗品",
  hat:"帽子", hair:"头发", face:"脸部", breast:"胸部", coat:"上衣", waist:"腰部", pants:"下装",
  shoes:"鞋", aurora:"光环", skin:"皮肤", name_tag:"名称装饰", dye:"染色与变装",
  creature:"宠物", pet_artifact:"宠物装备", feed:"宠物消耗品", quest:"任务道具", misc:"杂项与券类",
};

export const attributeNames: Record<string, string> = {
  physical_attack: "物理攻击力",
  magical_attack: "魔法攻击力",
  independent_attack: "独立攻击力",
  physical_defense: "物理防御力",
  magical_defense: "魔法防御力",
  strength: "力量",
  intelligence: "智力",
  vitality: "体力",
  spirit: "精神",
  hp_max: "HP 上限",
  mp_max: "MP 上限",
  attack_speed: "攻击速度",
  move_speed: "移动速度",
  cast_speed: "施放速度",
  physical_critical: "物理暴击",
  anti_magic: "抗魔值",
  magical_critical: "魔法暴击",
};
