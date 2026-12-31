# Notes conformance suite

Black-box HTTP tests for [`../SPEC.md`](../SPEC.md). Python 3.10+ standard library only — no installs.

```bash
# Start an implementation first (see its README), then:
python3 benchmarks/notes/conformance/conformance.py --base-url http://127.0.0.1:5001   # Kern
python3 benchmarks/notes/conformance/conformance.py --base-url http://127.0.0.1:5002   # Laravel Go
python3 benchmarks/notes/conformance/conformance.py --base-url http://127.0.0.1:5003   # Minimal API

# Verbose, or a single test:
python3 benchmarks/notes/conformance/conformance.py --base-url http://127.0.0.1:5001 -v
python3 benchmarks/notes/conformance/conformance.py --base-url http://127.0.0.1:5001 NotesTests.test_crud_lifecycle
```

The suite never assumes an empty database: every test registers its own users with random e-mail addresses. It
exits `0` when every test passes, `1` on failures and `2` when the server is not reachable.

Where the spec allows framework conventions to differ (for example `400` vs `422` for validation failures, or `401`
vs `422` for bad credentials), the suite accepts every allowed status but still requires the documented body shape
(`errors` keyed by field name) and identical success payloads (exact key sets, snake_case).
