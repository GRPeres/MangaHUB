import io
import re
import cv2
import numpy as np
import onnxruntime as ort
import yaml
from PIL import Image, ImageOps
from models import ROOT

cv2.setNumThreads(1)


def session(name):
    options = ort.SessionOptions()
    options.log_severity_level = 3
    options.intra_op_num_threads = options.inter_op_num_threads = 1
    options.enable_cpu_mem_arena = False
    return ort.InferenceSession(str(ROOT / (name + ".onnx")), options, providers=["CPUExecutionProvider"])


def infer(model, pixels):
    tensor = np.ascontiguousarray(pixels.transpose(2, 0, 1)[None], dtype=np.float32)
    return model.run(None, {model.get_inputs()[0].name: tensor})[0][0]


def detect(model, image):
    h, w = image.shape[:2]
    ratio = min(1, 960 / max(w, h))
    size = tuple(max(32, round(n * ratio / 32) * 32) for n in (w, h))
    pixels = cv2.resize(image, size).astype(np.float32) / 255
    prob = infer(model, (pixels - [.485, .456, .406]) / [.229, .224, .225])[0]
    contours = cv2.findContours((prob > .2).astype('uint8'), cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)[0]
    for contour in contours[:3000]:
        x, y, a, b = cv2.boundingRect(contour)
        if min(a, b) < 3:
            continue
        mask = np.zeros((b, a), np.uint8)
        cv2.drawContours(mask, [contour - [x, y]], -1, 1, -1)
        if cv2.mean(prob[y:y+b, x:x+a], mask)[0] < .45:
            continue
        centre, (dx, dy), angle = cv2.minAreaRect(contour)
        pad = 1.4 * dx * dy / max(dx + dy, 1)
        poly = cv2.boxPoints((centre, (dx + pad, dy + pad), angle))
        yield np.clip(poly / prob.shape[::-1], 0, 1) * [w, h]


def recognize(model, alphabet, crop):
    h, w = crop.shape[:2]
    if h > w * 1.5:
        crop = cv2.rotate(crop, cv2.ROTATE_90_COUNTERCLOCKWISE)
        h, w = w, h
    width = min(960, max(4, round(48 * w / h)))
    pixels = np.zeros((48, max(320, width), 3), np.float32)
    pixels[:, :width] = cv2.resize(crop, (width, 48)) / 127.5 - 1
    predictions = infer(model, pixels)
    if predictions.shape[-1] not in (len(alphabet), len(alphabet)-1):
        raise RuntimeError("Recognition dictionary mismatch")
    indices = predictions.argmax(axis=1)
    keep = (indices != 0) & (indices != np.roll(indices, 1))
    keep[0] = indices[0] != 0
    if not keep.any():
        return "", 0.
    return ''.join(alphabet[i] for i in indices[keep]), float(predictions.max(axis=1)[keep].mean())


def group(lines, rtl):
    groups = []
    for line in sorted(lines, key=lambda r: r[0][1]):
        (x, y, w, h), *_ = line
        for g in reversed(groups):
            a, b, c, d = g[-1][0]
            vertical = h > w and d > c
            if vertical:
                near = abs(y-b) < min(h,d)*.4 and abs(x-a) < max(w,c)*1.6
            else:
                near = abs(x+w/2-a-c/2) < max(w,c)*.36 and -.3*d < y-b-d < .65*d
            if near:
                g.append(line)
                break
        else:
            groups.append([line])
    return sorted(groups, key=lambda g: (g[0][0][1] // 50, g[0][0][0] * (-1 if rtl else 1)))


def classify(text, confidence, count):
    if confidence < .75 or not text.strip():
        return "uncertain"
    if re.search(r'credits|scanlation|translated by|https?://', text, re.I):
        return "credits"
    if len(text.strip()) <= 3 and count == 1:
        return "effect"
    if text.startswith(('[', '【')) or len(text) > 150:
        return "narration"
    return "dialogue"


def region(i, lines, width, height, rtl):
    if rtl and all(l[0][3] > l[0][2] for l in lines):
        lines.sort(key=lambda l: -l[0][0])
    polys = [l[3] / [width, height] for l in lines]
    points = np.vstack(polys)
    lo = points.min(axis=0)
    confidence = float(np.mean([l[2] for l in lines]))
    text = '\n'.join(l[1] for l in lines)
    return dict(id=i, readingOrder=i, bounds=[*lo, *(points.max(axis=0)-lo)],
                polygons=[p.tolist() for p in polys], confidence=confidence, text=text,
                type=classify(text, confidence, len(lines)))


class Engine:
    def __init__(self, name):
        manga = name == 'manga'
        rec = 'ko' if name == 'korean' else 'rec'
        self.det = session('manga_det' if manga else 'det')
        self.rec = session('manga_rec' if manga else rec)
        if manga:
            chars = (ROOT / 'manga.txt').read_text(encoding='utf8').splitlines()
        else:
            chars = yaml.safe_load((ROOT / (rec + '.yml')).read_bytes())['PostProcess']['character_dict']
        self.alphabet = [""] + chars + [" "]

    def extract(self, data, language):
        with Image.open(io.BytesIO(data)) as page:
            if page.width * page.height > 24000000:
                raise ValueError("Page exceeds 24 megapixels")
            image = cv2.cvtColor(np.asarray(ImageOps.exif_transpose(page).convert('RGB')), cv2.COLOR_RGB2BGR)
        h, w = image.shape[:2]
        rtl = language == 'ja' or language.startswith('zh')
        lines = []
        # Overlap tall strip tiles; only accept centres in each tile's own band.
        for start in range(0, h, 1400):
            offset = max(0, start-160)
            for poly in detect(self.det, image[offset:start+1560]):
                poly[:, 1] += offset
                if not start <= poly[:, 1].mean() < start+1400:
                    continue
                x, y, a, b = cv2.boundingRect(poly.astype(np.float32))
                if x >= w or y >= h:
                    continue
                text, score = recognize(self.rec, self.alphabet, image[y:y+b, x:x+a])
                lines.append(((x,y,a,b), text, score, poly))
                if len(lines) > 500:
                    raise ValueError("Too many regions")
        return dict(width=w, height=h, regions=[region(i,g,w,h,rtl) for i,g in enumerate(group(lines,rtl),1)])
