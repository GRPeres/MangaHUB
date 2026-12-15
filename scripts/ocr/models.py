"""Download only data files, at build time. Never execute model repository code."""
import os
from pathlib import Path
from urllib.request import urlretrieve

ROOT = Path(os.getenv("OCR_MODELS", "/models"))
MODELS = {
    "det": ("PaddlePaddle/PP-OCRv6_small_det_onnx", "28fe5895c24fd108c19eb3e8479f4ab385fbfc62"),
    "rec": ("PaddlePaddle/PP-OCRv6_small_rec_onnx", "b8f84f0b80c529de40b4fbb3544b84fa7233a513"),
    "ko": ("PaddlePaddle/korean_PP-OCRv5_mobile_rec_onnx", "5c6f574b8e2230adf4287b33e736d71b9fabd28e"),
    "manga": ("Kellenok/PP-OCRv6_manga", "d65838996a00ef6b1c73ca3a700d7a8c5fbbef8a"),
}

if __name__ == "__main__":
    ROOT.mkdir(parents=True, exist_ok=True)
    for name, (repo, rev) in MODELS.items():
        files = {"inference.onnx": name + ".onnx"}
        if name == "manga":
            files = {"det/manga_det.onnx": "manga_det.onnx", "rec/manga_rec.onnx": "manga_rec.onnx",
                     "ppocrv6_dict.txt": "manga.txt"}
        elif name != "det":
            files["inference.yml"] = name + ".yml"
        for source, target in files.items():
            urlretrieve(f"https://huggingface.co/{repo}/resolve/{rev}/{source}", ROOT / target)
