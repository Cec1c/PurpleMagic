// Package adminapi defines the private game-runtime management contract.
// It contains no web panel, database connection, scheduler or game transport.
package adminapi

import (
	"dnf90.local/gateway/internal/modules/dnf/moderation"
	"dnf90.local/gateway/internal/modules/dnf/onlineevent"
	"dnf90.local/gateway/internal/modules/dnf/qqbinding"
	"dnf90.local/gateway/internal/modules/dnf/repository"
)

const Version = 1
const Path = "/api/game/admin"

// AbyssTuning 是深渊爆率调参项：字段为空表示这一项不改。
type AbyssTuning struct {
	Scale  *int    `json:"scale,omitempty"`
	Rarity *string `json:"rarity,omitempty"`
	Window *string `json:"window,omitempty"`
}

// AbyssTuningState 是游戏侧回传的当前值与生效方式。
type AbyssTuningState struct {
	Scale      int    `json:"scale"`
	Rarity     string `json:"rarity"`
	Window     string `json:"window"`
	ScalePath  string `json:"scalePath"`
	RarityPath string `json:"rarityPath"`
	WindowPath string `json:"windowPath"`
	ScaleHot   bool   `json:"scaleHot"`
	RarityHot  bool   `json:"rarityHot"`
	WindowHot  bool   `json:"windowHot"`
}

type Request struct {
	AbyssTuning     *AbyssTuning                `json:"abyssTuning,omitempty"`
	InventoryEdit   *InventoryEditRequest       `json:"inventoryEdit,omitempty"`
	QQChange        *qqbinding.Change           `json:"qqChange,omitempty"`
	QQCheck         *qqbinding.CheckResult      `json:"qqCheck,omitempty"`
	PasswordReset   *PasswordReset              `json:"passwordReset,omitempty"`
	QQAck           *moderation.QQAck           `json:"qqAck,omitempty"`
	QQ              string                      `json:"qq,omitempty"`
	QQSettings      *qqbinding.Settings         `json:"qqSettings,omitempty"`
	QQComplete      *qqbinding.Complete         `json:"qqComplete,omitempty"`
	QQQuery         *qqbinding.Query            `json:"qqQuery,omitempty"`
	ModerationQuery *moderation.Query           `json:"moderationQuery,omitempty"`
	BanChange       *moderation.BanChange       `json:"banChange,omitempty"`
	AccountID       string                      `json:"accountId,omitempty"`
	Version         int                         `json:"version"`
	Action          string                      `json:"action"`
	CharacterID     uint16                      `json:"characterId,omitempty"`
	Revision        uint64                      `json:"revision,omitempty"`
	Changes         []onlineevent.ControlChange `json:"changes,omitempty"`
	ListType        byte                        `json:"listType,omitempty"`
	Slot            int16                       `json:"slot,omitempty"`
	Stack           *repository.ItemStack       `json:"stack,omitempty"`
}

type Response struct {
	AbyssTuning        *AbyssTuningState            `json:"abyssTuning,omitempty"`
	InventoryEdit      *InventoryEditStatus         `json:"inventoryEdit,omitempty"`
	QQChecks           []qqbinding.Check            `json:"qqChecks,omitempty"`
	QQChanged          bool                         `json:"qqChanged,omitempty"`
	PasswordReset      *PasswordResetResult         `json:"passwordReset,omitempty"`
	ErrorCode          string                       `json:"errorCode,omitempty"`
	BanTargets         *moderation.BanTargets       `json:"banTargets,omitempty"`
	QQActions          []moderation.QQAction        `json:"qqActions,omitempty"`
	QQBlocked          bool                         `json:"qqBlocked,omitempty"`
	QQSettings         *qqbinding.Settings          `json:"qqSettings,omitempty"`
	QQBinding          *qqbinding.Binding           `json:"qqBinding,omitempty"`
	QQBindings         *qqbinding.Page              `json:"qqBindings,omitempty"`
	Clears             *moderation.ClearPage        `json:"clears,omitempty"`
	Bans               *moderation.BanPage          `json:"bans,omitempty"`
	Ban                *moderation.Ban              `json:"ban,omitempty"`
	ModerationAccounts *moderation.AccountPage      `json:"moderationAccounts,omitempty"`
	CharacterEdit      *CharacterEditStatus         `json:"characterEdit,omitempty"`
	AccountEdit        *AccountEditStatus           `json:"accountEdit,omitempty"`
	OnlineSnapshot     *OnlineSnapshot              `json:"onlineSnapshot,omitempty"`
	Version            int                          `json:"version"`
	OK                 bool                         `json:"ok"`
	Error              string                       `json:"error,omitempty"`
	Online             bool                         `json:"online"`
	Activities         *onlineevent.ControlSnapshot `json:"activities,omitempty"`
	PremiumTypes       []int64                      `json:"premiumTypes,omitempty"`
	CrystalCubeItemIDs [6]int64                     `json:"crystalCubeItemIds,omitempty"`
	StackRow           []byte                       `json:"stackRow,omitempty"`
}
