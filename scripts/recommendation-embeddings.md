# Generate Shelf vectors

## Automatic TrueNAS job

After the matching API image is deployed, add the API environment setting and
the encoder service from [the TrueNAS example](../deploy.truenas.embeddings.example.yml)
to the **existing** MangaHub Custom App. Set the same random secret of at least
32 characters on both services. The encoder uses an internal API route; do not
publish a port or a tunnel route for it.

The encoder checks host `MemAvailable` and 10-second Linux memory pressure
before starting each batch. It waits five minutes if less than 1.5 GiB is
available, pressure is high, or it cannot read those measurements. At most
eight titles are encoded at a time, then the encoder process exits. If more
titles are pending, it waits 30 seconds and checks again. The supervisor stays
running without loading the model. The container is capped at one CPU and
768 MiB with no additional swap allowance. Existing recommendations keep
working while titles wait.

On TrueNAS, check the encoder container's logs for batch time, peak memory,
import totals, or memory deferrals. Use the PC flow below as a fallback.

## Manual PC fallback

Open **Admin > Operations > Recommendation embeddings** and export pending
titles. Each export contains up to 100 titles. Repeat after importing to
process any remaining entries, or to update titles with changed synopses or tags.

In PowerShell, from the project root:

```powershell
$venv = Join-Path $env:LOCALAPPDATA 'MangaHub\EmbeddingBenchmark\venv'
python -m venv $venv
$python = Join-Path $venv 'Scripts\python.exe'
& $python -m pip install numpy onnxruntime tokenizers huggingface_hub psutil
& $python .\scripts\benchmark-manga-embeddings.py `
    --export "$HOME\Downloads\mangahub-embedding-export.json" `
    --output "$HOME\Downloads\mangahub-embedding-results.json"
```

The first run downloads the pinned multilingual model. The script runs on
an AVX2-capable CPU, defaults to one thread, and does not upload the exported
text. Use a different results filename for each run. Select **Import vectors**
in Operations and open that results file.

In this manual flow the NAS never loads the model. Only public catalog metadata is exported, and
import rejects unsupported model versions and skips entries whose source metadata
changed. Shelf recommendations fall back to metadata ranking when a usable
vector is unavailable. Catalog discovery is unchanged.
