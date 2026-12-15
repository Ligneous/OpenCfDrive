package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"example.org/koofrcontract/internal/catalog"
	"example.org/koofrcontract/internal/strict"
)

const pin = "a85e45ea173c71fba29698c784a2af6173a3baafc522e67b409c3de6c4ad80c7"

type client struct {
	exe, temp, pass, obscured string
}

type limited struct{ b []byte }

func (w *limited) Write(p []byte) (int, error) {
	if len(w.b)+len(p) > catalog.Limit {
		return 0, catalog.Stop
	}
	w.b = append(w.b, p...)
	return len(p), nil
}

// Each child uses a new process with no inherited remote, proxy, profile or RC socket.
func (c client) invoke(ctx context.Context, endpoint string, args ...string) ([]byte, error) {
	cmd := exec.CommandContext(ctx, c.exe, append([]string{"--config", ""}, args...)...)
	cmd.Dir = c.temp
	cmd.Env = []string{"SystemRoot=" + os.Getenv("SystemRoot"), "TEMP=" + c.temp, "TMP=" + c.temp, "USERPROFILE=" + c.temp, "APPDATA=" + c.temp, "LOCALAPPDATA=" + c.temp}
	if endpoint != "" {
		cmd.Env = append(cmd.Env, "RCLONE_CONFIG_SAMPLE_TYPE=koofr", "RCLONE_CONFIG_SAMPLE_PROVIDER=other",
			"RCLONE_CONFIG_SAMPLE_ENDPOINT="+endpoint, "RCLONE_CONFIG_SAMPLE_USER=fixture",
			"RCLONE_CONFIG_SAMPLE_PASSWORD="+c.obscured, "RCLONE_CONFIG_SAMPLE_MOUNTID=fixture")
	}
	if endpoint == "" {
		cmd.Stdin = strings.NewReader(c.pass + "\n")
	}
	var w limited
	cmd.Stdout = &w
	if err := cmd.Run(); err != nil {
		return nil, catalog.Stop
	}
	return w.b, nil
}

func prepare(ctx context.Context, exe, temp string) (client, error) {
	if !filepath.IsAbs(exe) {
		return client{}, catalog.Stop
	}
	f, err := os.Open(exe)
	if err != nil {
		return client{}, catalog.Stop
	}
	defer f.Close()
	h := sha256.New()
	if _, err = io.Copy(h, f); err != nil || hex.EncodeToString(h.Sum(nil)) != pin {
		return client{}, catalog.Stop
	}
	var key [24]byte
	if _, err = rand.Read(key[:]); err != nil {
		return client{}, catalog.Stop
	}
	c := client{exe: exe, temp: temp, pass: hex.EncodeToString(key[:])}
	b, err := c.invoke(ctx, "", "obscure", "-")
	if err != nil {
		return client{}, err
	}
	c.obscured = strings.TrimSpace(string(b))
	return c, nil
}

func (c client) query(ctx context.Context, endpoint, name string) ([]byte, error) {
	op := "operations/list"
	if name != "" {
		op = "operations/stat"
	}
	body, _ := json.Marshal(map[string]any{"fs": "sample:catalog", "remote": name, "opt": map[string]any{"showHash": true, "hashTypes": []string{"md5"}, "noMimeType": true}})
	return c.invoke(ctx, endpoint, "rc", "--loopback", op, "--json", string(body), "--retries", "1", "--low-level-retries", "1", "--timeout", "5s", "--contimeout", "3s")
}

type item struct {
	Name, Path string
	IsDir      *bool
	Size       *int64
	Hashes     map[string]string
	ModTime    time.Time
}

func check(b []byte, name string, expected catalog.Catalog) error {
	var envelope map[string]json.RawMessage
	if !strict.UniqueJSON(b) || json.Unmarshal(b, &envelope) != nil || len(envelope) != 1 {
		return catalog.Stop
	}
	var rows []item
	want := expected.Index()
	if name == "" {
		if json.Unmarshal(envelope["list"], &rows) != nil || len(rows) != catalog.Count {
			return catalog.Stop
		}
	} else {
		var row item
		if json.Unmarshal(envelope["item"], &row) != nil || row.Name != name {
			return catalog.Stop
		}
		rows = []item{row}
	}
	for _, row := range rows {
		e, ok := want[row.Name]
		if !ok || row.Path != e.Name || row.IsDir == nil || *row.IsDir || row.Size == nil || *row.Size != *e.Size ||
			!row.ModTime.Equal(time.UnixMilli(e.Modified)) || !strings.EqualFold(row.Hashes["md5"], e.Hash) {
			return catalog.Stop
		}
		delete(want, row.Name)
	}
	return nil
}
