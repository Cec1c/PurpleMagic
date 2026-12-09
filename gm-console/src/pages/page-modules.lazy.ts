import { lazy } from "react";
import type { Section } from "../domain";
import type { DemoFixtures } from "./page-modules";

const loaders = {
  query: () => import("./Dashboard"),
  inventory: () => import("./Inventory"),
  accounts: () => import("./Players"),
  mail: () => import("./Mail"),
  quests: () => import("./Quests"),
  gm: () => import("./Gm"),
  "anti-cheat": () => import("./AntiCheat"),
  activities: () => import("./Activities"),
  benefits: () => import("./Benefits"),
  system: () => import("./SystemSettings"),
  settings: () => import("./Settings"),
} as const;

export const Dashboard = lazy(() => loaders.query().then((m) => ({ default: m.Dashboard })));
export const S5A9Page = lazy(() => import("./S5A9").then(m => ({ default: m.S5A9Page })));
export const Inventory = lazy(() => loaders.inventory().then((m) => ({ default: m.Inventory })));
export const Players = lazy(() => loaders.accounts().then((m) => ({ default: m.Players })));
export const PlayerPicker = lazy(() => loaders.accounts().then((m) => ({ default: m.PlayerPicker })));
export const MailPage = lazy(() => loaders.mail().then((m) => ({ default: m.MailPage })));
export const QuestPage = lazy(() => loaders.quests().then((m) => ({ default: m.QuestPage })));
export const GmPage = lazy(() => loaders.gm().then((m) => ({ default: m.GmPage })));
export const AntiCheatPage = lazy(() => loaders["anti-cheat"]().then((m) => ({ default: m.AntiCheatPage })));
export const ActivitiesPage = lazy(() => loaders.activities().then((m) => ({ default: m.ActivitiesPage })));
export const BenefitsPage = lazy(() => loaders.benefits().then((m) => ({ default: m.BenefitsPage })));
export const SystemSettings = lazy(() => loaders.system().then((m) => ({ default: m.SystemSettings })));
export const Settings = lazy(() => loaders.settings().then((m) => ({ default: m.Settings })));
export const AccountManagerModal = lazy(() =>
  import("../AccountManagerModal").then((m) => ({ default: m.AccountManagerModal })),
);

const preloaded = new Set<Section>();
export function preloadSection(section: Section): void {
  if (preloaded.has(section)) return;
  preloaded.add(section);
  void loaders[section]?.().catch(() => {
    preloaded.delete(section);
  });
}

export const syncFixtures: DemoFixtures | null = null;

export async function loadDemoFixtures(): Promise<DemoFixtures> {
  const m = await import("../fixtures");
  return {
    initialState: m.initialState,
    loadState: m.loadState,
    persistState: m.persistState,
  };
}
