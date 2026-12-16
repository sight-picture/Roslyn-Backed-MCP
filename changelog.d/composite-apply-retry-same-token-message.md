---
category: Fixed
---

- **Fixed:** `apply_composite` no longer says to retry with the same token after a failure that wrote nothing when the preview token was persisted to disk; that token is consumed by the failed apply, and the message now says to re-preview. In-memory tokens stay redeemable and keep the retry advice. Closes `composite-apply-retry-same-token-message`.
