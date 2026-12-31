"""Black-box conformance suite for the Notes comparison app (see ../SPEC.md).

Runs against a live server with nothing but the Python 3 standard library:

    python3 conformance.py --base-url http://127.0.0.1:5001
    NOTES_BASE_URL=http://127.0.0.1:5002 python3 conformance.py -v

Every implementation (Kern, Laravel Go, vanilla Minimal APIs) must pass it unchanged.
Tests create their own users with random e-mails, so they never assume an empty database.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
import re
import sys
import time
import unittest
import urllib.parse
import uuid
from datetime import datetime
from typing import Any

BASE_URL = os.environ.get("NOTES_BASE_URL", "http://127.0.0.1:5001")
PASSWORD = "correct-horse-battery"  # Test fixture only, never a real credential.

USER_KEYS = {"id", "name", "email"}
NOTE_KEYS = {"id", "title", "body", "visibility", "created_at", "updated_at"}
PUBLIC_NOTE_KEYS = {"id", "title", "body", "author", "created_at"}
PAGE_KEYS = {"data", "page", "per_page", "has_more"}
INVALID = (400, 422)


class Response:
    def __init__(self, status: int, headers: list[tuple[str, str]], body: bytes) -> None:
        self.status = status
        self.headers = headers
        self.body = body

    def header(self, name: str) -> str | None:
        for key, value in self.headers:
            if key.lower() == name.lower():
                return value
        return None

    def set_cookies(self) -> list[str]:
        return [value for key, value in self.headers if key.lower() == "set-cookie"]

    @property
    def text(self) -> str:
        return self.body.decode("utf-8", errors="replace")

    def json(self) -> Any:
        return json.loads(self.body)


class Client:
    """Tiny HTTP client with a cookie jar and no redirect following."""

    def __init__(self, base_url: str | None = None, bearer: str | None = None) -> None:
        parsed = urllib.parse.urlparse(base_url or BASE_URL)
        self.host = parsed.hostname or "127.0.0.1"
        self.port = parsed.port or 80
        self.cookies: dict[str, str] = {}
        self.bearer = bearer

    def request(
        self,
        method: str,
        path: str,
        json_body: Any = None,
        raw_body: bytes | None = None,
        content_type: str = "application/json",
        cookies: dict[str, str] | None = None,
        headers: dict[str, str] | None = None,
    ) -> Response:
        conn = http.client.HTTPConnection(self.host, self.port, timeout=30)
        # Browser-faithful same-origin client: frameworks with default CSRF protection accept either signal.
        all_headers = {"Accept": "application/json", "Sec-Fetch-Site": "same-origin"}
        body: bytes | None = None
        if json_body is not None:
            body = json.dumps(json_body).encode()
        elif raw_body is not None:
            body = raw_body
        if body is not None:
            all_headers["Content-Type"] = content_type
        jar = self.cookies if cookies is None else cookies
        if jar:
            all_headers["Cookie"] = "; ".join(f"{k}={v}" for k, v in jar.items())
            if "XSRF-TOKEN" in jar:
                all_headers["X-XSRF-TOKEN"] = urllib.parse.unquote(jar["XSRF-TOKEN"])
        if self.bearer:
            all_headers["Authorization"] = f"Bearer {self.bearer}"
        if headers:
            all_headers.update(headers)
        conn.request(method, path, body=body, headers=all_headers)
        raw = conn.getresponse()
        response = Response(raw.status, raw.getheaders(), raw.read())
        conn.close()
        if cookies is None:
            self._store(response)
        return response

    def _store(self, response: Response) -> None:
        for header in response.set_cookies():
            first, *attrs = [part.strip() for part in header.split(";")]
            name, _, value = first.partition("=")
            lowered = [a.lower() for a in attrs]
            expired = any(a.startswith("max-age=") and a[8:].lstrip("-").isdigit() and int(a[8:]) <= 0 for a in lowered)
            for attr in attrs:
                if attr.lower().startswith("expires="):
                    try:
                        when = datetime.strptime(attr[8:].strip(), "%a, %d %b %Y %H:%M:%S GMT")
                        expired = expired or when.timestamp() < time.time() - 86400
                    except ValueError:
                        pass
            if expired or value == "":
                self.cookies.pop(name, None)
            else:
                self.cookies[name] = value

    def get(self, path: str, **kw: Any) -> Response:
        return self.request("GET", path, **kw)

    def post(self, path: str, body: Any = None, **kw: Any) -> Response:
        return self.request("POST", path, json_body=body, **kw)

    def patch(self, path: str, body: Any = None, **kw: Any) -> Response:
        return self.request("PATCH", path, json_body=body, **kw)

    def delete(self, path: str, **kw: Any) -> Response:
        return self.request("DELETE", path, **kw)


def unique_email(prefix: str = "user") -> str:
    return f"{prefix}-{uuid.uuid4().hex[:12]}@example.com"


def register(client: Client | None = None, name: str = "Test User", email: str | None = None) -> dict[str, Any]:
    client = client or Client()
    email = email or unique_email()
    response = client.post("/api/register", {"name": name, "email": email, "password": PASSWORD})
    assert response.status == 201, f"register failed: {response.status} {response.text}"
    return response.json()


def signed_in(name: str = "Test User") -> tuple[Client, dict[str, Any]]:
    client = Client()
    user = register(client, name=name)
    response = client.post("/api/login", {"email": user["email"], "password": PASSWORD})
    assert response.status == 200, f"login failed: {response.status} {response.text}"
    return client, user


def create_note(client: Client, **fields: Any) -> dict[str, Any]:
    body = {"title": "A note"} | fields
    response = client.post("/api/notes", body)
    assert response.status == 201, f"create note failed: {response.status} {response.text}"
    return response.json()


class Base(unittest.TestCase):
    def assertStatus(self, response: Response, *expected: int) -> None:
        self.assertIn(response.status, expected, f"expected {expected}, got {response.status}: {response.text[:500]}")

    def assertFieldError(self, response: Response, field: str) -> None:
        self.assertStatus(response, *INVALID)
        payload = response.json()
        self.assertIsInstance(payload, dict, response.text)
        errors = payload.get("errors")
        self.assertIsInstance(errors, dict, f"no 'errors' object: {response.text[:500]}")
        keys = {str(k).lower() for k in errors}
        self.assertTrue(
            any(k == field or k.endswith("." + field) or k.endswith("$." + field) for k in keys),
            f"'errors' has no key for {field!r}: {sorted(keys)}",
        )

    def assertUser(self, payload: Any) -> None:
        self.assertEqual(set(payload), USER_KEYS, payload)
        self.assertIsInstance(payload["id"], int)

    def assertNote(self, payload: Any) -> None:
        self.assertEqual(set(payload), NOTE_KEYS, payload)
        self.assertIsInstance(payload["id"], int)
        self.assertIn(payload["visibility"], ("public", "private"))
        for key in ("created_at", "updated_at"):
            parse_time(payload[key])

    def assertPage(self, payload: Any, page: int) -> None:
        self.assertEqual(set(payload), PAGE_KEYS, payload)
        self.assertEqual(payload["page"], page)
        self.assertEqual(payload["per_page"], 20)
        self.assertIsInstance(payload["has_more"], bool)
        self.assertLessEqual(len(payload["data"]), 20)
        ids = [item["id"] for item in payload["data"]]
        self.assertEqual(ids, sorted(ids, reverse=True), "items must be ordered by id DESC")


def parse_time(value: str) -> datetime:
    normalized = re.sub(r"(\.\d{6})\d+", r"\1", value.replace("Z", "+00:00"))
    return datetime.fromisoformat(normalized)


class AnonymousTests(Base):
    def test_health(self) -> None:
        response = Client().get("/api/health")
        self.assertStatus(response, 200)
        self.assertEqual(response.json(), {"status": "ok"})

    def test_public_list_shape_and_visibility(self) -> None:
        client, user = signed_in(name="Public Author")
        private = create_note(client, title="secret", visibility="private")
        public = create_note(client, title="shared", body="hello", visibility="public")
        response = Client().get("/api/public/notes")
        self.assertStatus(response, 200)
        payload = response.json()
        self.assertPage(payload, 1)
        ids = [item["id"] for item in payload["data"]]
        self.assertIn(public["id"], ids)
        self.assertNotIn(private["id"], ids)
        item = next(i for i in payload["data"] if i["id"] == public["id"])
        self.assertEqual(set(item), PUBLIC_NOTE_KEYS, item)
        self.assertEqual(item["author"], {"id": user["id"], "name": "Public Author"})
        self.assertEqual(item["title"], "shared")
        self.assertEqual(item["body"], "hello")

    def test_public_list_pagination(self) -> None:
        client, _ = signed_in()
        for i in range(21):
            create_note(client, title=f"public {i}", visibility="public")
        first = Client().get("/api/public/notes?page=1").json()
        second = Client().get("/api/public/notes?page=2")
        self.assertStatus(second, 200)
        second = second.json()
        self.assertPage(first, 1)
        self.assertPage(second, 2)
        self.assertEqual(len(first["data"]), 20)
        self.assertTrue(first["has_more"])
        self.assertGreater(len(second["data"]), 0)
        self.assertLess(second["data"][0]["id"], first["data"][-1]["id"])

    def test_public_list_rejects_bad_page(self) -> None:
        for page in ("0", "-1", "abc", "10001", "1.5"):
            with self.subTest(page=page):
                self.assertStatus(Client().get(f"/api/public/notes?page={page}"), *INVALID)

    def test_public_show(self) -> None:
        client, user = signed_in(name="Shower")
        public = create_note(client, title="visible", visibility="public")
        private = create_note(client, title="hidden", visibility="private")
        response = Client().get(f"/api/public/notes/{public['id']}")
        self.assertStatus(response, 200)
        payload = response.json()
        self.assertEqual(set(payload), PUBLIC_NOTE_KEYS)
        self.assertEqual(payload["author"], {"id": user["id"], "name": "Shower"})
        self.assertStatus(Client().get(f"/api/public/notes/{private['id']}"), 404)
        self.assertStatus(Client().get("/api/public/notes/999999999"), 404)
        self.assertStatus(Client().get("/api/public/notes/abc"), 404, 400)

    def test_html_page_escapes_titles_and_authors(self) -> None:
        client, _ = signed_in(name="<i>Ann</i>")
        for i in range(19):
            create_note(client, title=f"filler {i}", visibility="public")
        create_note(client, title='<b>bold & "x"</b>', visibility="public")
        response = Client().get("/", headers={"Accept": "text/html"})
        self.assertStatus(response, 200)
        self.assertIn("text/html", (response.header("Content-Type") or "").lower())
        html = response.text
        self.assertTrue(html.lstrip().lower().startswith("<!doctype html>"), html[:80])
        self.assertIn("<title>Notes</title>", html)
        self.assertIn("Latest public notes", html)
        self.assertRegex(html, r"<ul[^>]*id=\"notes\"")
        self.assertIn("&lt;b&gt;bold &amp;", html)
        self.assertNotIn("<b>bold", html)
        self.assertIn("&lt;i&gt;Ann&lt;/i&gt;", html)
        self.assertNotIn("<i>Ann</i>", html)
        items = re.findall(r"<li\b", html.split('id="notes"', 1)[1].split("</ul>", 1)[0])
        self.assertEqual(len(items), 20)


class RegistrationTests(Base):
    def test_register_success(self) -> None:
        client = Client()
        email = unique_email("Mixed").replace("mixed", "MiXeD")
        response = client.post("/api/register", {"name": "Ada", "email": email, "password": PASSWORD})
        self.assertStatus(response, 201)
        payload = response.json()
        self.assertUser(payload)
        self.assertEqual(payload["email"], email.lower())
        self.assertEqual(payload["name"], "Ada")
        self.assertNotIn(PASSWORD, response.text)
        self.assertStatus(client.get("/api/me"), 401)

    def test_register_duplicate_email_case_insensitive(self) -> None:
        user = register()
        response = Client().post(
            "/api/register", {"name": "Dup", "email": user["email"].upper(), "password": PASSWORD}
        )
        self.assertStatus(response, 400, 409, 422)

    def test_register_field_validation(self) -> None:
        cases = [
            ("name", {"email": unique_email(), "password": PASSWORD}),
            ("name", {"name": "   ", "email": unique_email(), "password": PASSWORD}),
            ("name", {"name": "n" * 101, "email": unique_email(), "password": PASSWORD}),
            ("email", {"name": "Ada", "password": PASSWORD}),
            ("email", {"name": "Ada", "email": "not-an-email", "password": PASSWORD}),
            ("email", {"name": "Ada", "email": "a" * 243 + "@example.com", "password": PASSWORD}),
            ("password", {"name": "Ada", "email": unique_email()}),
            ("password", {"name": "Ada", "email": unique_email(), "password": "short7!"}),
            ("password", {"name": "Ada", "email": unique_email(), "password": "p" * 129}),
        ]
        for field, body in cases:
            with self.subTest(field=field, body={k: v[:20] for k, v in body.items()}):
                self.assertFieldError(Client().post("/api/register", body), field)

    def test_register_rejects_bad_payloads(self) -> None:
        base = {"name": "Ada", "email": unique_email(), "password": PASSWORD}
        cases = {
            "unknown field": json.dumps(base | {"admin": True}).encode(),
            "wrong type": json.dumps(base | {"name": 123}).encode(),
            "malformed": b'{"name": "Ada",',
            "array": b"[]",
        }
        for label, raw in cases.items():
            with self.subTest(case=label):
                self.assertStatus(Client().request("POST", "/api/register", raw_body=raw), *INVALID)

    def test_register_boundaries_accepted(self) -> None:
        response = Client().post(
            "/api/register", {"name": "n" * 100, "email": unique_email(), "password": "p" * 128}
        )
        self.assertStatus(response, 201)


class LoginTests(Base):
    def test_login_success_sets_http_only_session(self) -> None:
        client = Client()
        user = register(client, name="Login User")
        before = dict(client.cookies)
        response = client.post("/api/login", {"email": user["email"].upper(), "password": PASSWORD})
        self.assertStatus(response, 200)
        self.assertUser(response.json())
        self.assertEqual(response.json()["id"], user["id"])
        for name, value in before.items():
            if name in client.cookies:
                self.assertNotEqual(client.cookies[name], value, f"cookie {name} not regenerated on login")
        me = client.get("/api/me")
        self.assertStatus(me, 200)
        self.assertEqual(me.json(), user)

        session_cookies = [
            name for name, value in client.cookies.items()
            if Client().get("/api/me", cookies={name: value}).status == 200
        ]
        self.assertTrue(session_cookies, "no single cookie authenticates the session")
        attributes = {h.split("=", 1)[0].strip(): h.lower() for h in response.set_cookies()}
        for name in session_cookies:
            self.assertIn(name, attributes, "session cookie must be (re)issued by login")
            self.assertIn("httponly", attributes[name])
            self.assertIn("samesite=lax", attributes[name])

    def test_login_failures_do_not_enumerate(self) -> None:
        user = register()
        wrong_password = Client().post("/api/login", {"email": user["email"], "password": "wrong-password"})
        unknown_email = Client().post("/api/login", {"email": unique_email(), "password": PASSWORD})
        self.assertStatus(wrong_password, 401, 422)
        self.assertEqual(wrong_password.status, unknown_email.status)

    def test_login_bad_payloads(self) -> None:
        self.assertFieldError(Client().post("/api/login", {"password": PASSWORD}), "email")
        self.assertFieldError(Client().post("/api/login", {"email": unique_email()}), "password")
        self.assertStatus(Client().request("POST", "/api/login", raw_body=b"{"), *INVALID)
        self.assertStatus(
            Client().post("/api/login", {"email": unique_email(), "password": PASSWORD, "remember": "x", "extra": 1}),
            *INVALID,
        )


class AuthenticationRequiredTests(Base):
    def test_authenticated_endpoints_return_401(self) -> None:
        endpoints = [
            ("GET", "/api/me", None),
            ("POST", "/api/logout", None),
            ("POST", "/api/tokens", {"name": "cli"}),
            ("GET", "/api/notes", None),
            ("POST", "/api/notes", {"title": "x"}),
            ("GET", "/api/notes/1", None),
            ("PATCH", "/api/notes/1", {"title": "x"}),
            ("DELETE", "/api/notes/1", None),
        ]
        for method, path, body in endpoints:
            with self.subTest(method=method, path=path):
                self.assertStatus(Client().request(method, path, json_body=body), 401)
                self.assertStatus(Client(bearer="not-a-real-token").request(method, path, json_body=body), 401)

    def test_logout_invalidates_session_server_side(self) -> None:
        client, _ = signed_in()
        saved = dict(client.cookies)
        self.assertStatus(client.post("/api/logout"), 204)
        self.assertStatus(client.get("/api/me"), 401)
        self.assertStatus(Client().get("/api/me", cookies=saved), 401)


class NotesTests(Base):
    def test_crud_lifecycle(self) -> None:
        client, _ = signed_in()
        note = create_note(client, title="  First  ")
        self.assertNote(note)
        self.assertEqual(note["body"], "")
        self.assertEqual(note["visibility"], "private")

        shown = client.get(f"/api/notes/{note['id']}")
        self.assertStatus(shown, 200)
        self.assertEqual(shown.json()["id"], note["id"])

        listed = client.get("/api/notes")
        self.assertStatus(listed, 200)
        self.assertPage(listed.json(), 1)
        self.assertEqual(listed.json()["data"][0]["id"], note["id"])
        self.assertNote(listed.json()["data"][0])

        time.sleep(1.05)
        patched = client.patch(f"/api/notes/{note['id']}", {"body": "updated body"})
        self.assertStatus(patched, 200)
        patched = patched.json()
        self.assertNote(patched)
        self.assertEqual(patched["title"], note["title"])
        self.assertEqual(patched["visibility"], "private")
        self.assertEqual(patched["body"], "updated body")
        self.assertGreater(parse_time(patched["updated_at"]), parse_time(note["updated_at"]))

        patched2 = client.patch(f"/api/notes/{note['id']}", {"title": "Renamed", "visibility": "public"}).json()
        self.assertEqual((patched2["title"], patched2["body"], patched2["visibility"]), ("Renamed", "updated body", "public"))

        noop = client.patch(f"/api/notes/{note['id']}", {})
        self.assertStatus(noop, 200)
        self.assertEqual(noop.json()["title"], "Renamed")

        self.assertStatus(client.delete(f"/api/notes/{note['id']}"), 204)
        self.assertStatus(client.get(f"/api/notes/{note['id']}"), 404)
        self.assertStatus(client.delete(f"/api/notes/{note['id']}"), 404)
        self.assertStatus(client.patch(f"/api/notes/{note['id']}", {"title": "x"}), 404)

    def test_create_with_all_fields_and_boundaries(self) -> None:
        client, _ = signed_in()
        note = create_note(client, title="t" * 200, body="b" * 10000, visibility="public")
        self.assertEqual(len(note["title"]), 200)
        self.assertEqual(len(note["body"]), 10000)
        self.assertEqual(note["visibility"], "public")

    def test_create_validation(self) -> None:
        client, _ = signed_in()
        cases = [
            ("title", {}),
            ("title", {"title": ""}),
            ("title", {"title": "   "}),
            ("title", {"title": "t" * 201}),
            ("body", {"title": "ok", "body": "b" * 10001}),
            ("visibility", {"title": "ok", "visibility": "secret"}),
        ]
        for field, body in cases:
            with self.subTest(field=field, body={k: str(v)[:20] for k, v in body.items()}):
                self.assertFieldError(client.post("/api/notes", body), field)
        for label, raw in {
            "unknown": b'{"title":"ok","pinned":true}',
            "wrong type": b'{"title":5}',
            "malformed": b'{"title":',
            "array": b'["title"]',
        }.items():
            with self.subTest(case=label):
                self.assertStatus(client.request("POST", "/api/notes", raw_body=raw), *INVALID)

    def test_patch_validation(self) -> None:
        client, _ = signed_in()
        note = create_note(client, title="Keep me", body="keep", visibility="private")
        path = f"/api/notes/{note['id']}"
        for field, body in [
            ("title", {"title": None}),
            ("title", {"title": ""}),
            ("title", {"title": "   "}),
            ("title", {"title": "t" * 201}),
            ("body", {"body": "b" * 10001}),
            ("visibility", {"visibility": "secret"}),
        ]:
            with self.subTest(field=field, body={k: str(v)[:20] for k, v in body.items()}):
                self.assertFieldError(client.patch(path, body), field)
        for label, raw in {
            "unknown": b'{"pinned":true}',
            "wrong type": b'{"title":5}',
            "malformed": b"{",
        }.items():
            with self.subTest(case=label):
                self.assertStatus(client.request("PATCH", path, raw_body=raw), *INVALID)
        unchanged = client.get(path).json()
        self.assertEqual((unchanged["title"], unchanged["body"], unchanged["visibility"]), ("Keep me", "keep", "private"))

    def test_ownership_isolation(self) -> None:
        alice, _ = signed_in(name="Alice")
        bob, _ = signed_in(name="Bob")
        note = create_note(alice, title="alice only", visibility="public")
        path = f"/api/notes/{note['id']}"
        self.assertStatus(bob.get(path), 404)
        self.assertStatus(bob.patch(path, {"title": "hacked"}), 404)
        self.assertStatus(bob.delete(path), 404)
        self.assertNotIn(note["id"], [n["id"] for n in bob.get("/api/notes").json()["data"]])
        self.assertEqual(alice.get(path).json()["title"], "alice only")

    def test_own_list_pagination(self) -> None:
        client, _ = signed_in()
        created = [create_note(client, title=f"n{i}")["id"] for i in range(21)]
        first = client.get("/api/notes?page=1").json()
        second = client.get("/api/notes?page=2").json()
        self.assertPage(first, 1)
        self.assertPage(second, 2)
        self.assertEqual([n["id"] for n in first["data"]], sorted(created, reverse=True)[:20])
        self.assertTrue(first["has_more"])
        self.assertEqual([n["id"] for n in second["data"]], [min(created)])
        self.assertFalse(second["has_more"])
        empty = client.get("/api/notes?page=3").json()
        self.assertEqual(empty["data"], [])
        self.assertFalse(empty["has_more"])
        for page in ("0", "abc", "10001"):
            with self.subTest(page=page):
                self.assertStatus(client.get(f"/api/notes?page={page}"), *INVALID)

    def test_non_numeric_id(self) -> None:
        client, _ = signed_in()
        self.assertStatus(client.get("/api/notes/abc"), 404, 400)


class BearerTokenTests(Base):
    def test_token_lifecycle(self) -> None:
        client, user = signed_in()
        issued = client.post("/api/tokens", {"name": "cli"})
        self.assertStatus(issued, 201)
        payload = issued.json()
        self.assertEqual(set(payload), {"token"})
        token = payload["token"]
        self.assertIsInstance(token, str)
        self.assertGreaterEqual(len(token), 20)

        api = Client(bearer=token)
        me = api.get("/api/me")
        self.assertStatus(me, 200)
        self.assertEqual(me.json(), user)
        note = api.post("/api/notes", {"title": "via token"})
        self.assertStatus(note, 201)
        listed = api.get("/api/notes")
        self.assertStatus(listed, 200)
        self.assertEqual(listed.json()["data"][0]["id"], note.json()["id"])
        self.assertStatus(api.patch(f"/api/notes/{note.json()['id']}", {"title": "renamed"}), 200)
        self.assertStatus(api.delete(f"/api/notes/{note.json()['id']}"), 204)

        self.assertStatus(Client(bearer=token[:-2] + "zz").get("/api/me"), 401)

    def test_token_validation(self) -> None:
        client, _ = signed_in()
        self.assertFieldError(client.post("/api/tokens", {}), "name")
        self.assertFieldError(client.post("/api/tokens", {"name": "n" * 101}), "name")


def main() -> int:
    global BASE_URL
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default=BASE_URL)
    args, rest = parser.parse_known_args()
    BASE_URL = args.base_url.rstrip("/")
    try:
        health = Client().get("/api/health")
    except OSError as error:
        print(f"server at {BASE_URL} is not reachable: {error}", file=sys.stderr)
        return 2
    if health.status != 200:
        print(f"server at {BASE_URL} is not healthy: {health.status}", file=sys.stderr)
        return 2
    program = unittest.main(argv=[sys.argv[0], *rest], exit=False)
    return 0 if program.result.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())
