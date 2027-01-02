# Campaign HuggingFace — `Qwen/Qwen3-VL-30B-A3B-Instruct`

|  |  |
|---|---|
| **Provider** | `huggingface` |
| **Model** | `Qwen/Qwen3-VL-30B-A3B-Instruct` |
| **Endpoint** | `router.huggingface.co` |
| **Timestamp (UTC)** | 2027-01-02T12:37:49Z |
| **Commit** | `e8c6bfcef` |
| **Modes exercised** | M9 |
| **Temperature** | 0 |
| **Proof quality** | archived output |

## Results

| Mode | Protocol | Result | Detail | Duration |
|---|---|---|---|---|
| M9 | Vision / multimodal | ❌ | image transited (red background named) but the number 73 was not read: 3 red | 837 ms |

❌ **Failure** — 1 failed mode(s) · 0 ✅ · 1 ❌ · 0 ➖

> ➖ = mode not applicable to this provider or this model. Nothing was exercised, so there is
> nothing to fix — it is an absence of capability, not a defect.

## Points of attention (matrix §6.11)

Kept current in `llmproviders-test/lib/catalog.json`, `providers.huggingface.notes`.

## To carry into the matrix

Journal (§7):

```
| 2027-01-02 | HuggingFace `Qwen/Qwen3-VL-30B-A3B-Instruct` | campaign `llmproviders-test` | M9 | ❌ | `llmproviders-test/huggingface/2027-01-02-123748-Qwen_Qwen3-VL-30B-A3B-Instruct.md` | Archived output |
```

Model table (§6.11):

```
| `Qwen/Qwen3-VL-30B-A3B-Instruct` | | | M9 | ❌ | 2027-01-02 | e8c6bfcef | campaign 2027-01-02-123748-Qwen_Qwen3-VL-30B-A3B-Instruct.md |
```

<!-- orkeon-campaign-json -->
```json
{
  "provider": "huggingface",
  "model": "Qwen/Qwen3-VL-30B-A3B-Instruct",
  "endpointHost": "router.huggingface.co",
  "commit": "e8c6bfcef",
  "timestampUtc": "2027-01-02T12:37:49Z",
  "temperature": 0,
  "passed": 0,
  "failed": 1,
  "notApplicable": 0,
  "modes": [
    {
      "mode": "M9",
      "outcome": "failed",
      "symbol": "\u274C",
      "detail": "image transited (red background named) but the number 73 was not read: 3 red",
      "elapsedMs": 837
    }
  ]
}
```
