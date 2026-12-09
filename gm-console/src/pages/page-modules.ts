import type { Section } from "../domain";
import { AccountManagerModal } from "../AccountManagerModal";
import { Inventory } from "./Inventory";
import { Dashboard } from "./Dashboard";
import { Players, PlayerPicker } from "./Players";
import { MailPage } from "./Mail";
import { QuestPage } from "./Quests";
import { GmPage } from "./Gm";
import { AntiCheatPage } from "./AntiCheat";
import { ActivitiesPage } from "./Activities";
import { BenefitsPage } from "./Benefits";
import { SystemSettings } from "./SystemSettings";
import { Settings } from "./Settings";
import { S5A9Page } from "./S5A9";
import { initialState, loadState, persistState } from "../fixtures";

export type DemoFixtures = {
  initialState: typeof initialState;
  loadState: typeof loadState;
  persistState: typeof persistState;
};

export const syncFixtures: DemoFixtures | null = {
  initialState,
  loadState,
  persistState,
};

export async function loadDemoFixtures(): Promise<DemoFixtures> {
  return syncFixtures!;
}

export function preloadSection(_section: Section): void {}

export {
	S5A9Page,
  AccountManagerModal,
  Inventory,
  Dashboard,
  Players,
  PlayerPicker,
  MailPage,
  QuestPage,
  GmPage,
  AntiCheatPage,
  ActivitiesPage,
  BenefitsPage,
  SystemSettings,
  Settings,
};
