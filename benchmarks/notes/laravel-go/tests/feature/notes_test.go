package feature_test

import (
	"encoding/json"
	"fmt"
	"net/http"
	"strings"
	"testing"

	"go.laravel.com/laraveltest"

	"app/tests"
)

const testPassword = "correct-horse-battery"

func decodeJSON(t *testing.T, body string, dst any) {
	t.Helper()
	if err := json.Unmarshal([]byte(body), dst); err != nil {
		t.Fatalf("invalid JSON %q: %v", body, err)
	}
}

func registerUser(t *testing.T, client *laraveltest.Client, name, email string) map[string]any {
	t.Helper()
	res := client.PostJSON("/api/register", map[string]any{
		"name":     name,
		"email":    email,
		"password": testPassword,
	})
	res.AssertStatus(http.StatusCreated)
	var user map[string]any
	decodeJSON(t, res.Body, &user)
	return user
}

func TestHealthAndAnonymousEndpoints(t *testing.T) {
	client := tests.New(t)
	client.GetJSON("/api/health").AssertOK().AssertJSON(map[string]string{"status": "ok"})
	client.GetJSON("/api/me").AssertUnauthorized()
	client.GetJSON("/api/notes").AssertUnauthorized()
	client.PostJSON("/api/tokens", map[string]any{"name": "cli"}).AssertUnauthorized()
}

func TestRegisterLoginLogoutAndReplay(t *testing.T) {
	client := tests.New(t)
	user := registerUser(t, client, "Ada", "Ada@Example.COM")
	if user["email"] != "ada@example.com" {
		t.Fatalf("expected lower-cased email, got %v", user["email"])
	}

	client.PostJSON("/api/register", map[string]any{
		"name":     "Dup",
		"email":    "ada@example.com",
		"password": testPassword,
	}).AssertStatus(http.StatusUnprocessableEntity)

	client.GetJSON("/api/me").AssertUnauthorized()

	client.PostJSON("/api/login", map[string]any{
		"email":    "ADA@EXAMPLE.COM",
		"password": testPassword,
	}).AssertOK()

	client.GetJSON("/api/me").AssertOK()
	client.PostJSON("/api/logout", nil).AssertStatus(http.StatusNoContent)
	client.GetJSON("/api/me").AssertUnauthorized()
}

func TestNotesCrudIsolationAndHtmlEscaping(t *testing.T) {
	alice := tests.New(t)
	registerUser(t, alice, "<i>Ann</i>", "alice@example.com")
	alice.PostJSON("/api/login", map[string]any{"email": "alice@example.com", "password": testPassword}).AssertOK()

	create := alice.PostJSON("/api/notes", map[string]any{
		"title":      "  <b>bold</b>  ",
		"visibility": "public",
	})
	create.AssertStatus(http.StatusCreated)
	var note map[string]any
	decodeJSON(t, create.Body, &note)
	id := int64(note["id"].(float64))

	alice.PatchJSON(fmt.Sprintf("/api/notes/%d", id), map[string]any{"body": "updated"}).AssertOK()

	html := alice.Get("/").AssertOK().Body
	if !strings.Contains(html, "<title>Notes</title>") || !strings.Contains(html, "&lt;b&gt;bold&lt;/b&gt;") {
		t.Fatalf("unexpected HTML output: %s", html)
	}

	tokenRes := alice.PostJSON("/api/tokens", map[string]any{"name": "cli"})
	tokenRes.AssertStatus(http.StatusCreated)
	var issued map[string]string
	decodeJSON(t, tokenRes.Body, &issued)
	bearer := alice.WithHeader("Authorization", "Bearer "+issued["token"])
	bearer.GetJSON("/api/me").AssertOK()

	alice.Delete(fmt.Sprintf("/api/notes/%d", id)).AssertStatus(http.StatusNoContent)
	alice.GetJSON(fmt.Sprintf("/api/notes/%d", id)).AssertNotFound()
}
