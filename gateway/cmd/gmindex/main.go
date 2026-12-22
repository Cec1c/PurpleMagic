// gmindex prepares GM static definitions offline, without a database or listener.
package main

import (
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"os"
	"os/signal"
	"path/filepath"

	platformpvf "dnf90.local/gateway/internal/platform/pvf"
	"dnf90.local/gateway/internal/services/gmtool"
)

func main() {
	file := flag.String("pvf", "", "approved Script.pvf path")
	hash := flag.String("sha256", "", "full approved PVF SHA256")
	directory := flag.String("directory-index", "", "existing PVF disk directory")
	summary := flag.String("item-index", "", "item summary path beside the output indexes")
	out := flag.String("out", "", "build the disk directory and items.json in this directory")
	flag.Parse()
	if *out != "" {
		if *summary != "" || *directory != "" {
			flag.Usage()
			os.Exit(2)
		}
		*directory = filepath.Join(*out, "directory.idx")
		*summary = filepath.Join(*out, "items.json")
	}
	if flag.NArg() != 0 || *file == "" || *hash == "" || *directory == "" || *summary == "" {
		flag.Usage()
		os.Exit(2)
	}
	ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt)
	defer cancel()
	var e error
	if *out != "" {
		e = buildItems(ctx, *file, *directory, *hash, *summary)
	} else {
		e = run(ctx, *file, *directory, *hash, *summary)
	}
	if e != nil {
		fmt.Fprintln(os.Stderr, e)
		os.Exit(1)
	}
}
func run(ctx context.Context, file, directory, hash, summary string) error {
	source, e := platformpvf.OpenDisk(file, directory, hash)
	if e != nil {
		return e
	}
	defer source.Close()
	report, e := gmtool.BuildProfessionIndex(ctx, source, summary)
	if e != nil {
		return e
	}
	expert, e := gmtool.BuildExpertJobIndex(ctx, source, summary)
	if e != nil {
		return e
	}
	return json.NewEncoder(os.Stdout).Encode(map[string]any{"profession": report, "expertJob": expert})
}

func buildItems(ctx context.Context, file, directory, hash, summary string) error {
	if err := os.MkdirAll(filepath.Dir(directory), 0755); err != nil {
		return err
	}
	if _, err := os.Stat(directory); os.IsNotExist(err) {
		if err := platformpvf.BuildDiskIndex(ctx, file, hash, directory); err != nil {
			return err
		}
	}
	source, err := platformpvf.OpenDisk(file, directory, hash)
	if err != nil {
		return err
	}
	defer source.Close()
	report, err := gmtool.BuildItemIndex(ctx, source, summary)
	if err != nil {
		return err
	}
	return json.NewEncoder(os.Stdout).Encode(map[string]any{"directory": directory, "items": report})
}
