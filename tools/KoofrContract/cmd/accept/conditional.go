//go:build !phasea

package main

import (
	"fmt"
	sdk "github.com/koofr/go-koofrclient"
	"io"
	"net/url"
	"strings"
)

var grant string

func allowed(s scope) bool                        { return true }
func authorized(s scope, next func() string) bool { return grant != "" && grant == s.seal() }

func conditional(c *sdk.KoofrClient, s scope, api, prefix string, routes map[string]string, gate *audit, rows []sdk.FileInfo, out io.Writer) error {
	var err error
	// One case per disposable prefix. Even a successful response needs a separate check.
	if len(rows) != 1 {
		return stopped
	}
	row := rows[0]
	if s.action == "empty" || s.action == "nonempty" {
		if row.Type != "dir" || row.Name != "folder" {
			return stopped
		}
		path := prefix + "/folder"
		routes["GET "+api+"list?path="+url.QueryEscape(path)] = "listing"
		children, err := c.FilesList(s.mount, path)
		if err != nil {
			return stopped
		}
		if s.action == "empty" && len(children) != 0 {
			return stopped
		}
		if s.action == "nonempty" && (len(children) != 1 || children[0].Name != "original" || children[0].Type != "file" ||
			children[0].Size != 9 || children[0].Hash != digest("fixture-a")) {
			return stopped
		}
		routes["DELETE "+api+"remove?"+url.Values{"path": {path}, "removeIfEmpty": {""}}.Encode()] = "remove-if-empty"
		err = c.FilesDeleteWithOptions(s.mount, path, &sdk.DeleteOptions{RemoveIfEmpty: true})
	} else {
		hash := digest("fixture-a")
		if row.Name != "original" || row.Type != "file" || row.Size != 9 || row.Hash != hash {
			return stopped
		}
		if strings.HasPrefix(s.action, "deny-") {
			hash = digest("fixture-b")
		}
		if strings.HasSuffix(s.action, "delete") {
			path := prefix + "/original"
			routes["DELETE "+api+"remove?"+url.Values{"path": {path}, "removeIfHash": {hash}}.Encode()] = "conditional-delete"
			err = c.FilesDeleteWithOptions(s.mount, path, &sdk.DeleteOptions{RemoveIfHash: &hash})
		} else {
			routes["POST /content"+api+"put?"+url.Values{"path": {prefix}, "filename": {"original"}, "info": {"true"},
				"overwriteIfHash": {hash}, "autorename": {"false"}}.Encode()] = "conditional-put"
			var info *sdk.FileInfo
			info, err = c.FilesPutWithOptions(s.mount, prefix, "original", strings.NewReader("fixture-b"), &sdk.PutOptions{OverwriteIfHash: &hash, NoRename: true})
			if info == nil || info.Name != "original" || info.Hash != digest("fixture-b") {
				return stopped
			}
		}
	}
	if err != nil || gate.writes != 1 || strings.HasPrefix(s.action, "deny-") || s.action == "nonempty" {
		return stopped
	}
	fmt.Fprintln(out, "receipt only, independently reconcile before any other operation")
	return nil
}
