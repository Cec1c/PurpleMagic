package management

import (
	"context"
	"strings"
	"testing"
)

func TestS5A9ConfigNeverRequiresOrInitializesDatabase(t *testing.T) {
	t.Setenv("PURPLEMAGIC_S5A9_ADMIN_TOKEN", strings.Repeat("u", 40))
	c := Config{Backend: "s5a9", Listen: "127.0.0.1:8081", S5A9AdminURL: "http://127.0.0.1:8082", ServiceToken: strings.Repeat("s", 40), PVFSHA256: strings.Repeat("a", 64)}
	if err := c.Validate(); err != nil {
		t.Fatal(err)
	}
	if err := InitializeSchema(context.Background(), c); err == nil || !strings.Contains(err.Error(), "HTTP only") {
		t.Fatal(err)
	}
	c.Backend = ""
	defaultError := c.Validate()
	c.Backend = "s5a3"
	explicitError := c.Validate()
	if defaultError == nil || explicitError == nil || defaultError.Error() != explicitError.Error() {
		t.Fatal("default backend changed", defaultError, explicitError)
	}
	c.Backend = "other"
	if c.Validate() == nil {
		t.Fatal("unknown backend accepted")
	}
}
