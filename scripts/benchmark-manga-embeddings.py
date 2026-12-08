"""Run an isolated, CPU-only synopsis embedding benchmark; no MangaHub DB writes."""

import argparse
import hashlib
import json
import os
from pathlib import Path
from threading import Event, Thread
from time import perf_counter, process_time
from urllib.parse import urlencode
from urllib.request import Request, urlopen

MODEL = "sentence-transformers/paraphrase-multilingual-MiniLM-L12-v2"
REVISION = "e8f8c211226b894fcb81acc59f3b34ba3efd5f42"
ONNX_FILE = "onnx/model_quint8_avx2.onnx"
MODEL_KEY = "multilingual-minilm-l12-e8f8c211-onnx-avx2-v1"


def public_synopses(count):
    texts = []
    for offset in range(0, 300, 100):
        url = "https://api.mangadex.org/manga?" + urlencode(
            {"limit": 100, "offset": offset, "order[followedCount]": "desc"}
        )
        request = Request(url, headers={"User-Agent": "MangaHub/1.0 (embedding benchmark)"})
        with urlopen(request, timeout=30) as response:
            titles = json.load(response)["data"]
        for title in titles:
            descriptions = title["attributes"].get("description", {})
            # Prefer English, then use a nonempty localized synopsis.
            synopsis = descriptions.get("en") or next((v for v in descriptions.values() if v.strip()), "")
            if synopsis.strip():
                texts.append(synopsis.strip())
            if len(texts) == count:
                return texts
    return texts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--count", type=int, default=50)
    parser.add_argument("--threads", type=int, default=1)
    parser.add_argument("--batch-size", type=int, default=4)
    parser.add_argument("--input", type=Path, help="Optional local JSON array of synopsis strings")
    parser.add_argument("--export", type=Path, help="Pending titles JSON downloaded from MangaHub")
    parser.add_argument("--output", type=Path, help="Write encoded vectors for MangaHub import")
    args = parser.parse_args()
    if not 2 <= args.count <= 200 or not 1 <= args.threads <= 8 or not 1 <= args.batch_size <= 16:
        parser.error("count must be 2-200, threads 1-8, and batch size 1-16")
    if bool(args.export) != bool(args.output) or (args.export and args.input):
        parser.error("--export and --output must be used together, without --input")
    if args.output and args.output.exists():
        parser.error("output file already exists; choose a new filename")
    os.environ["TOKENIZERS_PARALLELISM"] = "false"
    os.environ["OPENBLAS_NUM_THREADS"] = str(args.threads)
    os.environ["OMP_NUM_THREADS"] = str(args.threads)
    import numpy as np
    import onnxruntime as ort
    import psutil
    from huggingface_hub import hf_hub_download
    from tokenizers import Tokenizer

    items = None
    if args.export:
        packet = json.loads(args.export.read_text(encoding="utf-8-sig"))
        items = packet.get("items")
        if packet.get("model") != MODEL_KEY or packet.get("dimensions") != 384 or not isinstance(items, list) or not 1 <= len(items) <= 100:
            parser.error("not a supported MangaHub embedding export")
        texts = [item["text"] for item in items]
        if any(hashlib.sha256(text.encode("utf-8")).hexdigest().upper() != item["fingerprint"]
               for item, text in zip(items, texts)):
            parser.error("export text does not match its fingerprint")
        args.count = len(texts)
    elif args.input:
        data = json.loads(args.input.read_text(encoding="utf-8-sig"))
        if not isinstance(data, list) or not all(isinstance(text, str) for text in data):
            parser.error("--input must contain a JSON array of strings")
        texts = [text.strip() for text in data if text.strip()][:args.count]
    else:
        texts = public_synopses(args.count)
    if len(texts) != args.count:
        parser.error(f"expected {args.count} nonempty synopses, found {len(texts)}")

    files = {file: hf_hub_download(MODEL, file, revision=REVISION, token=False)
             for file in ("tokenizer.json", ONNX_FILE)}
    config = ort.SessionOptions()
    config.intra_op_num_threads = args.threads
    config.inter_op_num_threads = 1
    config.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    config.add_session_config_entry("session.intra_op.allow_spinning", "0")

    process = psutil.Process()
    baseline = process.memory_info().rss
    peak = baseline
    stop = Event()

    def sample_memory():
        nonlocal peak
        while not stop.wait(0.01):
            memory = process.memory_info()
            peak = max(peak, memory.rss, getattr(memory, "peak_wset", 0))

    sampler = Thread(target=sample_memory, daemon=True)
    sampler.start()
    warm_start = perf_counter()
    try:
        tokenizer = Tokenizer.from_file(files["tokenizer.json"])
        tokenizer.enable_truncation(max_length=128)
        tokenizer.enable_padding(pad_id=tokenizer.token_to_id("<pad>"), pad_token="<pad>")
        session = ort.InferenceSession(files[ONNX_FILE], config, providers=["CPUExecutionProvider"])
        names = [item.name for item in session.get_inputs()]
        load = perf_counter() - warm_start

        def encode(batch):
            encoded = tokenizer.encode_batch(batch)
            feeds = {name: np.asarray([getattr(item, attr) for item in encoded], dtype=np.int64)
                     for name, attr in (("input_ids", "ids"), ("attention_mask", "attention_mask"),
                                        ("token_type_ids", "type_ids")) if name in names}
            tokens = session.run(None, feeds)[0]
            mask = feeds["attention_mask"][..., None]
            pooled = (tokens * mask).sum(axis=1) / mask.sum(axis=1)
            pooled /= np.maximum(np.linalg.norm(pooled, axis=1, keepdims=True), 1e-12)
            return pooled.astype(np.float32)

        encode(texts[:args.batch_size])
        start, cpu_start = perf_counter(), process_time()
        vectors = np.concatenate([encode(texts[i:i + args.batch_size])
                                  for i in range(0, len(texts), args.batch_size)])
        duration, cpu = perf_counter() - start, process_time() - cpu_start
        if vectors.shape != (args.count, 384) or not np.isfinite(vectors).all():
            raise RuntimeError("Unexpected embedding output")
        # Measure ranking separately, independent of model inference.
        rank_start = perf_counter()
        for _ in range(100):
            np.argsort(-(vectors @ vectors[0]))
        rank_ms = (perf_counter() - rank_start) * 10
    finally:
        stop.set()
        sampler.join()

    if items is not None:
        result = {"model": MODEL_KEY, "dimensions": 384, "items": [
            {"id": item["id"], "fingerprint": item["fingerprint"],
             "vector": [round(float(value), 8) for value in vector]}
            for item, vector in zip(items, vectors)
        ]}
        with args.output.open("x", encoding="utf-8") as file:
            json.dump(result, file, ensure_ascii=True, allow_nan=False, separators=(",", ":"))

    print(json.dumps({
        "model": MODEL, "synopses": len(texts), "threads": args.threads, "batch_size": args.batch_size,
        "model_mib": round(Path(files[ONNX_FILE]).stat().st_size / (1024 ** 2), 1),
        "model_load_seconds": round(load, 3), "encoding_wall_seconds": round(duration, 3),
        "encoding_cpu_seconds": round(cpu, 3), "synopses_per_second": round(len(texts) / duration, 1),
        "baseline_rss_mib": round(baseline / (1024 ** 2), 1), "peak_rss_mib": round(peak / (1024 ** 2), 1),
        "vector_bytes": vectors.nbytes, "mean_rank_ms": round(rank_ms, 4)
    }, indent=2))


if __name__ == "__main__":
    main()
