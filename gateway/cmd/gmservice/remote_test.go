package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestRemoteConfigNeedsNoLocalPVFOrCatalogListener(t *testing.T) {
	c := config{CatalogMode: "remote", Listen: "127.0.0.1:8080", PublicOrigin: "https://gm.example.invalid", LoginKeySHA256: strings.Repeat("a", 64), SessionStorePath: "fixture.sessions.json"}
	p := filepath.Join(t.TempDir(), "fixture.json")
	write := func() {
		raw, _ := json.Marshal(c)
		if e := os.WriteFile(p, raw, 0600); e != nil {
			t.Fatal(e)
		}
	}
	write()
	if _, e := readConfig(p); e != nil {
		t.Fatal(e)
	}
	c.SessionStorePath = ""
	write()
	if _, e := readConfig(p); e == nil {
		t.Fatal("remote remembered sessions have no store")
	}
	c.SessionStorePath = "fixture.sessions.json"
	c.ScanEnabled = true
	write()
	if _, e := readConfig(p); e == nil {
		t.Fatal("remote benefit scanning enabled")
	}
	c.ScanEnabled = false
	c.CatalogMode = "local"
	write()
	if _, e := readConfig(p); e == nil {
		t.Fatal("local validation weakened")
	}
}
