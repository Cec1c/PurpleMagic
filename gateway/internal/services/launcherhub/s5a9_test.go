package launcherhub

import (
	"crypto"
	"crypto/rsa"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestS5A9ProfilePolicies(t *testing.T) {
	for _, p := range []Profile{{}, {ServerProfile: "s5a3"}, {ServerProfile: "s5a9", ChannelServerID: 2147483647}, {ServerProfile: "s5a9", RegistrationURL: "https://register.example.test/api/register", RegistrationCertificateSHA256: strings.Repeat("a", 64)}} {
		if err := p.validateDirectory(); err != nil {
			t.Fatal(err)
		}
	}
	for _, p := range []Profile{{ServerProfile: "S5A9"}, {ServerProfile: "unknown"}, {ServerProfile: "s5a9", ChannelHistory: &History{}}, {ServerProfile: "s5a9", EnableQQBinding: true}, {ServerProfile: "s5a9", RequireQQBinding: true}, {ServerProfile: "s5a9", RegistrationURL: "http://example.test/api/register"}, {ServerProfile: "s5a9", RegistrationURL: "https://example.test/api/register?secret=x"}, {ServerProfile: "s5a9", RegistrationURL: "https://example.test/wrong"}, {RegistrationURL: "https://example.test/api/register"}, {ServerProfile: "s5a9", RegistrationCertificateSHA256: strings.Repeat("a", 64)}} {
		if p.validateDirectory() == nil {
			t.Fatalf("invalid policy accepted: %+v", p)
		}
	}
	raw, _ := json.Marshal(Profile{})
	if strings.Contains(string(raw), "ServerProfile") || strings.Contains(string(raw), "Registration") {
		t.Fatal("legacy signed profile representation changed")
	}
}

func TestS5A9SignedContentAndBootstrap(t *testing.T) {
	h, key := fixture(t)
	h.profile.ServerProfile = "s5a9"
	h.profile.RegistrationURL = "https://register.example.test/api/register"
	h.profile.ChannelServerID = 300
	s, m := upstreamFixture(h)
	m.Files[0].Path = "client/ARAD.exe"
	allowed := []string{"ARADbase.dll", "D95Native.dll", "95JP.dll", "DpsMeter.ini", "dps/meter.png", "SoundPacks/music.npk"}
	denied := []string{"DNF.exe", "other.dll", "CombatPower.dll", "DpsMeter.dll", "dps/image.png.exe", "dps/tool.dll", "SoundPacks/tool.exe", "plugins/D95Native.dll"}
	for _, name := range append(allowed, denied...) {
		m.Files = append(m.Files, File{Path: "client/" + name, Length: 1, Sha256: strings.Repeat("f", 64), Downloadable: true})
	}
	verified, hash, err := verifyUpstream(upstreamBytes(t, key, m, false), s, "stable")
	if err != nil {
		t.Fatal(err)
	}
	content, err := selectContent(verified, s, h.profile, hash)
	if err != nil || len(content.Files) != 4+len(allowed) {
		t.Fatalf("content selection: %+v %v", content, err)
	}
	for _, f := range content.Files {
		for _, name := range denied {
			if f.Path == name {
				t.Fatal("denied file published", name)
			}
		}
	}
	legacy := h.profile
	legacy.ServerProfile = ""
	legacy.RegistrationURL = ""
	legacy.ChannelServerID = 0
	legacyContent, err := selectContent(verified, s, legacy, hash)
	if err == nil { // The synthetic DNF hash does not match the approved legacy EXE.
		t.Fatal("95 manifest accepted as legacy content", legacyContent)
	}
	broken := verified
	broken.Files = append([]File(nil), verified.Files...)
	broken.Files[0].Sha256 = strings.Repeat("0", 64)
	if _, err = selectContent(broken, s, h.profile, hash); err == nil {
		t.Fatal("wrong ARAD hash accepted")
	}
	broken.Files = verified.Files[1:]
	if _, err = selectContent(broken, s, h.profile, hash); err == nil {
		t.Fatal("missing ARAD accepted")
	}
	for _, name := range []string{"client/../ARAD.exe", "client/dps/CON.png", "client/dps/a.png:stream", "client/dps/a.png."} {
		bad := verified
		bad.Files = append(append([]File(nil), verified.Files...), File{Path: name, Length: 1, Sha256: strings.Repeat("e", 64), Downloadable: true})
		if _, _, err = verifyUpstream(upstreamBytes(t, key, bad, false), s, "stable"); err == nil {
			t.Fatal("unsafe signed path accepted", name)
		}
	}
	h.state.Published.Profile = h.profile
	h.state.Published.Content = content
	h.state.Published.Sequence++
	raw, _ := json.Marshal(h.profile)
	if err = os.WriteFile(h.cfg.ProfileFile, raw, 0600); err != nil {
		t.Fatal(err)
	}
	if err = h.save(); err != nil {
		t.Fatal(err)
	}
	h, err = New(h.cfg)
	if err != nil {
		t.Fatal(err)
	}
	w := call(h.PublicHandler(), "GET", "/launcher/v2/bootstrap.json", "", nil, "", "")
	if w.Code != 200 {
		t.Fatal(w.Code)
	}
	var envelope Envelope
	if err = json.Unmarshal(w.Body.Bytes(), &envelope); err != nil {
		t.Fatal(err)
	}
	raw, err = base64.StdEncoding.DecodeString(envelope.Payload)
	if err != nil {
		t.Fatal(err)
	}
	sig, err := base64.StdEncoding.DecodeString(envelope.Signature)
	if err != nil {
		t.Fatal(err)
	}
	digest := sha256.Sum256(raw)
	if err = rsa.VerifyPSS(&key.PublicKey, crypto.SHA256, digest[:], sig, &rsa.PSSOptions{SaltLength: rsa.PSSSaltLengthEqualsHash}); err != nil {
		t.Fatal(err)
	}
	var published Bootstrap
	if err = json.Unmarshal(raw, &published); err != nil {
		t.Fatal(err)
	}
	if published.Profile.ServerProfile != "s5a9" || published.Profile.RegistrationURL != h.profile.RegistrationURL || published.Content.Files[0].Path != "ARAD.exe" {
		t.Fatal("95 signed contract lost after restart")
	}
	before, err := os.ReadFile(filepath.Join(h.cfg.DataDir, "state.json"))
	if err != nil {
		t.Fatal(err)
	}
	for _, p := range []Profile{legacy, func() Profile {
		p := h.profile
		p.RegistrationURL = "https://changed.example.test/api/register"
		return p
	}()} {
		changed, _ := json.Marshal(p)
		if err = os.WriteFile(h.cfg.ProfileFile, changed, 0600); err != nil {
			t.Fatal(err)
		}
		if _, err = New(h.cfg); err == nil {
			t.Fatal("restart silently switched client/registration destination")
		}
		after, _ := os.ReadFile(filepath.Join(h.cfg.DataDir, "state.json"))
		if string(before) != string(after) {
			t.Fatal("rejected restart mutated publication")
		}
	}
}
