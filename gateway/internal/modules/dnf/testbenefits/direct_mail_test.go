package testbenefits

import "testing"

func TestDirectMailReceiptLayouts(t *testing.T) {
	for _, tc := range []struct {
		ids   []string
		slots int
		ok    bool
	}{
		{nil, 1, false}, {[]string{"1"}, 0, true}, {[]string{"1"}, 10, true},
		{[]string{"1", "2"}, 2, true}, {[]string{"1", "2"}, 3, false},
		{[]string{"1", "1"}, 2, false}, {[]string{""}, 1, false},
	} {
		if validDirectMailIDs(tc.ids, tc.slots) != tc.ok {
			t.Errorf("ids=%v slots=%d", tc.ids, tc.slots)
		}
	}
}
