# Paymob fixtures

**Two kinds of file live here.**

- **`recorded-*` files were recorded** in Paymob's Egyptian sandbox on 2026-12-08: a card payment, its POST and GET callbacks, a lookup, and a void callback. Before they were changed, their signatures were checked against Paymob's own `hmac`. Then:
  - the merchant's phone, company email and name were replaced
  - the account ids were replaced (`owner`/`user_id` → `1000001`, `profile_id` → `1000002`)
  - the payment token and the tunnel URLs were replaced
  - each callback was re-signed with the dummy key below

  Paymob ids (orders, transactions), amounts and times are as recorded.
- **Every other file was written by hand** from Paymob's documentation (developers.paymob.com: create intention, transaction inquiry, refund, void, HMAC calculation) and its Postman collections. Their ids, names and amounts are made up. Replace them with recordings as they come (docs/plan/phase-5a-paymob.md, P5a-01).

## Signatures
Each callback is signed with the dummy HMAC secret `paymob-fixture-hmac-not-a-secret`, using Paymob's documented scheme:
- HMAC-SHA512, lowercase hex;
- computed over the values of 20 fixed fields, in a fixed order, joined with nothing between them;
- booleans written as `true`/`false`.

The script that generated the files is separate from the C# verifier, so these signatures act as golden vectors.

**Provisional:** Paymob doesn't document how a JSON `null` is written into the signed string. `processed-wallet-null-pan.json` signs it as the empty string, which is how Paymob's PHP and Node samples behave. The recorded card payments had no `null` among the signed fields, so a recording with one (a wallet payment) must still confirm this (P5a-02).

## Layout
| Folder | What | Shape |
|---|---|---|
| `api/` | Paymob's answers to the calls PayGate makes | `{ status, response }` |
| `webhooks/` | Processed callbacks (`POST`, JSON) | `{ query: { hmac }, body }` |
| `returns/` | Response callbacks (the browser's `GET` to the redirection URL) | `{ query: [[name, value], …] }` |
