package gmtool

import "strings"

func normalizeIconPath(path string) string {
	path = strings.ReplaceAll(strings.TrimSpace(path), "\\", "/")
	for strings.Contains(path, "//") {
		path = strings.ReplaceAll(path, "//", "/")
	}
	return strings.TrimPrefix(strings.TrimLeft(strings.ToLower(path), "/"), "sprite/")
}

func itemBinding(value string) string {
	value = strings.Join(strings.Fields(strings.Trim(strings.ToLower(value), " []")), "_")
	switch value {
	case "avatar_trade":
		return "free"
	case "free", "account", "trade", "sealing", "trade_delete", "trade_limit", "sealing_trade":
		return value
	default:
		return "unknown"
	}
}

// The item category disambiguates cards from ordinary profession ingredients.
func itemCategory(kind, tag, category string) (string, string) {
	if strings.Trim(strings.ToLower(category), " []") == "monster card" {
		return "enchant", "card"
	}
	if kind == "equipment" {
		switch tag {
		case "weapon", "support weapon":
			return "equipment", "weapon"
		case "coat", "shoulder", "pants", "shoes", "waist":
			return "equipment", "armor"
		case "amulet", "wrist", "ring":
			return "equipment", "jewelry"
		case "support", "magic stone", "earring", "flag", "charm":
			return "equipment", "special"
		case "title name":
			return "equipment", "title"
		case "creature":
			return "pet", "creature"
		case "artifact red", "artifact green", "artifact blue":
			return "pet", "pet_artifact"
		case "name tag":
			return "avatar", "name_tag"
		}
		if slot, ok := strings.CutSuffix(tag, " avatar"); ok {
			return "avatar", slot
		}
		return "other", "misc"
	}
	switch tag {
	case "material", "material instant item":
		return "material", "material"
	case "recipe":
		return "profession", "recipe"
	case "material expert job":
		return "profession", "ingredient"
	case "expert town potion":
		return "profession", "potion"
	case "monster tarot card":
		return "enchant", "card"
	case "enchant waste":
		return "enchant", "orb"
	case "auto enchant":
		return "enchant", "auto"
	case "avatar emblem":
		return "enchant", "emblem"
	case "flag gem":
		return "enchant", "gem"
	case "booster":
		return "box", "box"
	case "booster selection":
		return "box", "selection"
	case "booster random", "random reward item":
		return "box", "random"
	case "usable cera package", "cera package", "cera booster", "avatar gift", "set":
		return "box", "package"
	case "feed", "creature", "creature expitem":
		return "pet", "feed"
	case "dye", "disguise", "random disguise":
		return "avatar", "dye"
	case "quest", "quest receive":
		return "other", "quest"
	case "throw":
		return "consumable", "throw"
	case "contract":
		return "consumable", "contract"
	case "waste", "unlimited waste", "town and dungeon", "unlimited town and dungeon", "waste instant item":
		return "consumable", "use"
	case "gold kaleido", "upgrade limit cube", "item upgrad buff usual upgrade", "item upgrad buff amplify upgrade":
		return "consumable", "upgrade"
	case "teleport potion", "auto use special buff", "scale effect", "only effect", "roulette buff", "global effect", "npc teleport potion", "equipment effect":
		return "consumable", "effect"
	}
	if strings.Contains(tag, "legacy") {
		return "box", "legacy"
	}
	return "other", "misc"
}
