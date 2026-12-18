//go:build metaread || rangeread

package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
)

// The user-observed missing path is modeled on the empty sample. A returned
// path on the original exercises a second shape, without assuming it is live.
type offlineMetadata struct{ fixture }

func (s *offlineMetadata) RoundTrip(r *http.Request) (*http.Response, error) {
	res, err := s.fixture.RoundTrip(r)
	if err != nil || (s.index != 2 && s.index != 4) {
		return res, err
	}
	data, err := io.ReadAll(res.Body)
	res.Body.Close()
	if err != nil {
		return nil, err
	}
	doc := parse(data)
	if s.index == 2 {
		doc["name"], _ = json.Marshal("Koofr")
	} else {
		delete(doc, "path")
	}
	data, err = json.Marshal(doc)
	if err != nil {
		return nil, err
	}
	res.Body = io.NopCloser(bytes.NewReader(data))
	res.ContentLength = int64(len(data))
	return res, nil
}
