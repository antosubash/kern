package strict

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"slices"

	"go.laravel.com/web"
)

// RejectUnknown inspects a JSON request body (leaving r.Body intact for
// r.Validate) and returns a 400 response if the body is malformed, not a JSON
// object, or contains any key outside allowed.
func RejectUnknown(r *web.Request, allowed ...string) *web.Response {
	if r.Body == nil {
		return web.JSON(map[string]string{"message": "Invalid JSON body."}).WithStatus(http.StatusBadRequest)
	}
	raw, err := io.ReadAll(r.Body)
	if err != nil {
		return web.JSON(map[string]string{"message": "Invalid JSON body."}).WithStatus(http.StatusBadRequest)
	}
	r.Body = io.NopCloser(bytes.NewReader(raw))

	if len(bytes.TrimSpace(raw)) == 0 {
		return web.JSON(map[string]string{"message": "Request body must be a JSON object."}).WithStatus(http.StatusBadRequest)
	}

	var obj map[string]json.RawMessage
	if err := json.Unmarshal(raw, &obj); err != nil || obj == nil {
		return web.JSON(map[string]string{"message": "Request body must be a valid JSON object."}).WithStatus(http.StatusBadRequest)
	}

	for key := range obj {
		if !slices.Contains(allowed, key) {
			return web.JSON(map[string]string{"message": "Unknown field: " + key}).WithStatus(http.StatusBadRequest)
		}
	}
	return nil
}
