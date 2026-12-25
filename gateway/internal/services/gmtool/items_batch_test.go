package gmtool

import (
	"context"
	"errors"
	"reflect"
	"testing"
)

type reverseItemSource map[string]string

func (s reverseItemSource) ReadText(path string) (string, error) {
	text, ok := s[path]
	if !ok {
		return "", errors.New("missing item")
	}
	return text, nil
}

func (s reverseItemSource) WalkTextsByChunk(ctx context.Context, paths []string, visit func(int, string, error)) error {
	for i := len(paths) - 1; i >= 0; i-- {
		if err := ctx.Err(); err != nil {
			return err
		}
		text, err := s.ReadText(paths[i])
		visit(i, text, err)
	}
	return nil
}

func TestItemBatchPreservesPositions(t *testing.T) {
	source := reverseItemSource{"a": "[name]\n`first`\n", "b": "[name]\n`last`\n"}
	entries := []itemEntry{{ID: 1, PVFPath: "a"}, {ID: 2, PVFPath: "missing"}, {ID: 3, PVFPath: "b"}}
	want := append([]itemEntry(nil), entries...)
	for i := range want {
		parseItemEntry(source, &want[i])
	}
	if err := parseItemBatch(t.Context(), source, entries); err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(entries, want) || !entries[1].Invalid || entries[0].Name == entries[2].Name {
		t.Fatalf("unexpected batch: %+v", entries)
	}
}
