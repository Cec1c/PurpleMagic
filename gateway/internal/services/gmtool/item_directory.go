package gmtool

import (
	"errors"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"time"
)

type itemFilters struct {
	kind, primary, sub, stack, expiration, order, term string
	id                                                 uint32
	hasMaxLevel                                        bool
	job, minLevel, maxLevel, offset                    int
	rarities                                           map[int]bool
	bindings                                           map[string]bool
}

var primaryCategories = []string{"equipment", "consumable", "material", "box", "enchant", "profession", "avatar", "pet", "other"}

func parseItemFilters(r *http.Request) (v1Query, itemFilters, error) {
	q, err := v1ParseQuery(r, "kind", "primary", "sub", "minLevel", "maxLevel", "rarity", "usableJob", "attach", "stack", "expiration", "sort", "offset")
	v := q.Values
	f := itemFilters{
		kind: v.Get("kind"), primary: v.Get("primary"), sub: v.Get("sub"),
		stack: v.Get("stack"), expiration: v.Get("expiration"), order: v.Get("sort"),
		job: -1, term: strings.ToLower(q.Q), hasMaxLevel: v.Has("maxLevel"),
	}
	if err != nil {
		return q, f, err
	}
	invalid := errors.New("invalid item filter")
	if f.primary == "all" {
		f.primary = ""
	}
	if f.sub == "all" {
		f.sub = ""
	}
	if f.stack == "all" {
		f.stack = ""
	}
	if f.expiration == "all" {
		f.expiration = ""
	}
	if f.primary != "" && !slices.Contains(primaryCategories, f.primary) ||
		len(f.sub) > 64 || f.kind != "" && f.kind != "stackable" && f.kind != "equipment" ||
		!slices.Contains([]string{"", "stackable", "non_stackable"}, f.stack) ||
		!slices.Contains([]string{"", "limited", "none", "active"}, f.expiration) ||
		!slices.Contains([]string{"", "id", "level", "grade", "rarity", "name", "mix"}, f.order) ||
		q.Cursor != "" && v.Has("offset") {
		return q, f, invalid
	}
	if id, e := strconv.ParseUint(q.Q, 10, 32); e == nil {
		f.id = uint32(id)
	}
	for key, dst := range map[string]*int{"minLevel": &f.minLevel, "maxLevel": &f.maxLevel, "offset": &f.offset, "usableJob": &f.job} {
		if v.Has(key) {
			n, e := strconv.ParseInt(v.Get(key), 10, 32)
			if e != nil || (key == "usableJob" && (n < -2 || n == -1 || n > 15)) || (key != "usableJob" && n < 0) {
				return q, f, invalid
			}
			*dst = int(n)
		}
	}
	if f.hasMaxLevel && f.maxLevel < f.minLevel {
		return q, f, invalid
	}
	if raw := v.Get("rarity"); raw != "" {
		if len(raw) > 32 {
			return q, f, invalid
		}
		f.rarities = map[int]bool{}
		for _, part := range strings.Split(raw, ",") {
			n, e := strconv.Atoi(part)
			if e != nil || n < -1 || n > 6 {
				return q, f, invalid
			}
			f.rarities[n] = true
		}
	}
	if raw := v.Get("attach"); raw != "" {
		if len(raw) > 128 {
			return q, f, invalid
		}
		f.bindings = map[string]bool{}
		for _, part := range strings.Split(raw, ",") {
			if part == "" || part != itemBinding(part) {
				return q, f, invalid
			}
			f.bindings[part] = true
		}
	}
	return q, f, nil
}

func (f *itemFilters) unfiltered() bool {
	return f.kind == "" && f.stack == "" && f.expiration == "" && f.term == "" && f.job == -1 && f.minLevel == 0 && !f.hasMaxLevel && len(f.rarities) == 0 && len(f.bindings) == 0
}

func (f *itemFilters) matches(e *itemEntry, now int64) bool {
	if f.kind != "" && f.kind != e.Kind || len(f.rarities) > 0 && !f.rarities[e.Rarity] ||
		len(f.bindings) > 0 && !f.bindings[e.AttachType] || e.MinLevel < f.minLevel ||
		f.hasMaxLevel && e.MinLevel > f.maxLevel {
		return false
	}
	if f.stack != "" && (f.stack == "stackable") != (e.Kind == "stackable" && e.StackLimit != 1) {
		return false
	}
	if f.expiration != "" && !matchItemExpiration(*e, f.expiration, now) {
		return false
	}
	if f.job == -2 && !isUnrestrictedUsableJob(e.UsableJob) || f.job >= 0 && !usableByJob(e.UsableJob, f.job) {
		return false
	}
	if f.term == "" {
		return true
	}
	if f.id != 0 || f.term == "0" {
		return e.ID == f.id
	}
	return strings.Contains(strings.ToLower(e.Name), f.term)
}

type itemFacets struct {
	primary map[string]int
	sub     map[string]map[string]int
	total   int
}

func countItems(entries []itemEntry, f itemFilters) itemFacets {
	c := itemFacets{primary: map[string]int{}, sub: map[string]map[string]int{}}
	for _, p := range primaryCategories {
		c.primary[p] = 0
		c.sub[p] = map[string]int{}
	}
	now := time.Now().Unix()
	for i := range entries {
		e := &entries[i]
		if !f.matches(e, now) {
			continue
		}
		c.total++
		c.primary[e.Primary]++
		if children := c.sub[e.Primary]; children != nil {
			children[e.Sub]++
		}
	}
	return c
}

// Facets ignore their own selection so sibling options remain navigable.
func (ix *itemIndex) facets(f itemFilters) itemFacets {
	ix.mu.RLock()
	snapshot, entries := ix.counts, ix.entries
	ix.mu.RUnlock()
	if f.unfiltered() {
		return snapshot
	}
	c := countItems(entries, f)
	for sub := range snapshot.sub[f.primary] {
		if _, ok := c.sub[f.primary][sub]; !ok {
			c.sub[f.primary][sub] = 0
		}
	}
	return c
}

func (ix *itemIndex) directory(f itemFilters, limit int) ([]*itemEntry, int) {
	entries := ix.snapshot()
	// Saved items and exact ID searches share the in-memory lookup.
	if f.id != 0 {
		e, ok := ix.lookup(f.id)
		if !ok {
			return nil, 0
		}
		entries = []itemEntry{e}
	}
	now := time.Now().Unix()
	sorted := f.order != "" && f.order != "id"
	page := make([]*itemEntry, 0, limit)
	total := 0
	for i := range entries {
		e := &entries[i]
		if f.primary != "" && e.Primary != f.primary || f.sub != "" && e.Sub != f.sub || !f.matches(e, now) {
			continue
		}
		if sorted || (total >= f.offset && len(page) < limit) {
			page = append(page, e)
		}
		total++
	}
	if f.offset >= total {
		return nil, total
	}
	if !sorted {
		return page, total
	}
	// The index is in item ID order. Preserve this tie-break for every page.
	if f.order == "mix" {
		groups := map[int][]*itemEntry{}
		var grades []int
		for _, e := range page {
			if len(groups[e.Rarity]) == 0 {
				grades = append(grades, e.Rarity)
			}
			groups[e.Rarity] = append(groups[e.Rarity], e)
		}
		page = page[:0]
		for i := 0; len(page) < total; i++ {
			for _, grade := range grades {
				if i < len(groups[grade]) {
					page = append(page, groups[grade][i])
				}
			}
		}
	} else {
		slices.SortStableFunc(page, func(a, b *itemEntry) int {
			switch f.order {
			case "name":
				return strings.Compare(a.Name, b.Name)
			case "level":
				return b.MinLevel - a.MinLevel
			default:
				return b.Rarity - a.Rarity
			}
		})
	}
	return page[f.offset:min(total, f.offset+limit)], total
}
