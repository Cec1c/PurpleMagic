package adminops

import (
	"testing"
	"time"

	"dnf90.local/gateway/internal/modules/dnf/repository"
)

func TestCharacterGoldRevisionIgnoresUpdatedAt(t *testing.T) {
	base := repository.CharacterRecord{
		CharacterID: "10",
		AccountID:   "wallet:1",
		Stats:       map[string]int64{"gold": 100, "gm_gold_sequence_v1": 2, "delete_flag": 0},
		UpdatedAt:   time.Unix(10, 0).UTC(),
	}
	changed := repository.CloneCharacter(base)
	changed.UpdatedAt = base.UpdatedAt.Add(24 * time.Hour)
	if got, want := CharacterGoldRevision(changed), CharacterGoldRevision(base); got != want {
		t.Fatalf("UpdatedAt changed gold revision: got %s want %s", got, want)
	}
	changed.Stats["gold"]++
	if CharacterGoldRevision(changed) == CharacterGoldRevision(base) {
		t.Fatal("gold changes must change revision")
	}
}
