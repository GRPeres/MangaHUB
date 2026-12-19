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


def detector_size(w, h):
    # Use spare pixels on rectangular pages, without exceeding the old square peak.
    ratio = min(1.25, 1152 / max(w, h), 960 / (w*h)**.5)
    size = tuple(max(32, round(n * ratio / 32) * 32) for n in (w, h))
    if size[0] * size[1] > 960**2:
        return tuple(max(32, int(n * ratio / 32) * 32) for n in (w, h))
    return size


def detect(model, image):
    h, w = image.shape[:2]
    size = detector_size(w, h)
    pixels = cv2.resize(image, size).astype(np.float32) / 255
    pixels -= [.485, .456, .406]
    pixels /= [.229, .224, .225]
    prob = infer(model, pixels)[0]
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


def vertical_direction(model, alphabet, crop, text, score):
    # The normal recognizer turns tall lines counterclockwise. Try the inverse.
    other, confidence = recognize(model, alphabet, cv2.rotate(crop, cv2.ROTATE_90_CLOCKWISE))
    def strong(value, probability):
        return probability >= .82 and sum(c.isalnum() for c in value) >= 3
    if strong(other, confidence) and confidence - score >= .12:
        return other, confidence, -90
    if strong(text, score) and score - confidence >= .12:
        return text, score, 90
    return text, score, 0


def read_line(model, alphabet, crop, retry):
    text, score = recognize(model, alphabet, crop)
    if not retry or (text.strip() and score >= .8):
        return text, score, False
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    enhanced = cv2.createCLAHE(clipLimit=2., tileGridSize=(4, 4)).apply(gray)
    candidate, confidence = recognize(model, alphabet, cv2.cvtColor(enhanced, cv2.COLOR_GRAY2BGR))
    if candidate.strip() and confidence >= max(.6, score + .05):
        return candidate, confidence, True
    return text, score, True


def split_lobes(mask, indices, boxes, labels):
    """A neck must lie in empty space, with broad paper on both sides."""
    for axis in (1, 0):
        spans = mask if axis else mask.T
        widths = spans.shape[1] - spans.argmax(1) - spans[:, ::-1].argmax(1)
        widths[~spans.any(1)] = 0
        order = sorted(indices, key=lambda i: boxes[i][axis])
        end = 0
        for k, i in enumerate(order[:-1], 1):
            end = max(end, boxes[i][axis] + boxes[i][axis+2])
            start = boxes[order[k]][axis]
            if start-end < 3 or end < 1 or start >= len(widths):
                continue
            gap = widths[end:start]
            # Require three consecutive narrow slices to reject ink and noise.
            neck = np.maximum.reduce([gap[:-2], gap[1:-1], gap[2:]])
            if neck.min() <= .55 * min(widths[:end].max(), widths[start:].max()):
                for j in order[k:]:
                    labels[j] += ((axis, end),)
                return


def bubble_ids(image, lines):
    """Find enclosed light/dark interiors. Keep ink holes and open balloons unassigned."""
    height, width = image.shape[:2]
    scale = min(1., 1200 / width, 3200 / height)
    size = (max(1, round(width*scale)), max(1, round(height*scale)))
    gray = cv2.cvtColor(cv2.resize(image, size), cv2.COLOR_BGR2GRAY)
    rows, cols = gray.shape
    labels = [None] * len(lines)
    for dark, threshold in ((False, 210), (True, 45), (False, 175), (True, 80)):
        if None not in labels:
            break
        mask = (gray < threshold if dark else gray > threshold).astype(np.uint8)
        # Seal small breaks in the outline before identifying the interior.
        mask = cv2.morphologyEx(mask, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
        _, ids, stats, _ = cv2.connectedComponentsWithStats(mask, connectivity=4)
        members = {}
        for i, ((x, y, w, h), *_) in enumerate(lines):
            if labels[i] is not None:
                continue
            roi = ids[int(y*scale):int((y+h)*scale), int(x*scale):int((x+w)*scale)]
            if not roi.size:
                continue
            values, counts = np.unique(roi[roi != 0], return_counts=True)
            if not len(values) or counts.max() < roi.size * .24:
                continue
            label = values[counts.argmax()]
            a, b, cw, ch, area = stats[label]
            if a == 0 or b == 0 or a+cw >= cols or b+ch >= rows:
                continue
            if (cw >= w*scale*.85 and ch >= h*scale*.85 and area >= roi.size*.9
                    and area >= cw*ch*.25 and cw*ch < min(cols*rows*.28, cols**2*.36)):
                labels[i] = (dark, threshold, int(label))
                members.setdefault(label, []).append(i)
        for label, indices in members.items():
            if len(indices) < 2:
                continue
            a, b, cw, ch, _ = stats[label]
            boxes = {}
            for i in indices:
                x, y, w, h = lines[i][0]
                boxes[i] = (int(x*scale)-a, int(y*scale)-b,
                            int(np.ceil(w*scale)), int(np.ceil(h*scale)))
            split_lobes(ids[b:b+ch, a:a+cw] == label, indices, boxes, labels)
        # The last ROI is a view and would retain the entire label image.
        del roi, ids, stats, mask
    return labels


def join_words(lines, interiors):
    """Re-crop split words together before CTC decoding to avoid duplicate edge letters."""
    rows, owners = [], []
    for line, owner in sorted(zip(lines, interiors), key=lambda p: p[0][0][0]):
        (x, y, w, h), _, _, poly = line
        if owner and w >= h:
            for j in reversed(range(len(rows))):
                (a,b,c,d), _, _, points = rows[j]
                if (owners[j] == owner and c >= d and abs(y+h/2-b-d/2) < .35*max(h,d)
                        and -min(w,c)*.4 <= x-a-c <= max(h,d)*1.5):
                    top = min(y,b)
                    hull = cv2.convexHull(np.vstack([points,poly]).astype(np.float32)).reshape(-1,2)
                    rows[j] = ((a,top,max(x+w,a+c)-a,max(y+h,b+d)-top), "", 0., hull)
                    break
            else:
                rows.append(line)
                owners.append(owner)
            continue
        rows.append(line)
        owners.append(owner)
    return rows, owners


def group(lines, rtl, interiors=None):
    if interiors is None:
        interiors = [None]*len(lines)
    groups = []
    owners = []
    for line, owner in sorted(zip(lines, interiors), key=lambda pair: pair[0][0][1]):
        (x, y, w, h), *_ = line
        for j in reversed(range(len(groups))):
            g = groups[j]
            if owner and owners[j] and owner != owners[j]:
                continue
            same = owner is not None and owner == owners[j]
            a, b, c, d = g[-1][0]
            vertical = h > w and d > c
            if vertical:
                near = abs(y-b) < max(h,d)*(.7 if same else .4) and abs(x-a) < max(w,c)*1.6
            else:
                # Recognition boxes are padded, so consecutive lines often overlap.
                step = (y+h/2-b-d/2) / max(1, (h+d)/2)
                near = (.32 < step < (1.85 if same else 1.28)
                        and abs(x+w/2-a-c/2) < max(w,c)*(.64 if same else .36))
            if near:
                g.append(line)
                owners[j] = owners[j] or owner
                break
        else:
            groups.append([line])
            owners.append(owner)
    # Anchor rows to the first region, not arbitrary 50px boundaries.
    # Connected lobes keep separate overlays but share a turn in the conversation.
    turns = {}
    for i, (g, owner) in enumerate(zip(groups, owners)):
        # Stacked lobes belong to one top-to-bottom turn even if the lower
        # paragraph starts farther right on a right-to-left page.
        if isinstance(owner, tuple) and len(owner) == 4 and owner[3][0] == 1:
            owner = owner[:3]
        turns.setdefault(owner if owner else i, []).append(g)
    groups = list(turns.values())
    ordered = []
    while groups:
        first = groups[0][0][0][0]
        tolerance = min(first[2], first[3]) * 2
        end = next((i for i,g in enumerate(groups) if g[0][0][0][1] > first[1]+tolerance), len(groups))
        for turn in sorted(groups[:end], key=lambda g:g[0][0][0][0], reverse=rtl):
            ordered.extend(turn)
        groups = groups[end:]
    return ordered


def is_effect(line, owner, language, width):
    (x, y, w, h), text, confidence, poly = line
    if owner is not None:
        return False
    letters = ''.join(c for c in text if c.isalpha())
    if len(letters) > 14:
        return False
    if re.fullmatch(r'boom+|ba[d]+um|thud|wham|swoosh|whoosh|clang|clack|kapow|crash|bam|ドン+|ゴゴ+|ガタッ?', letters, re.I):
        return True
    kana = sum('\u3040' <= c <= '\u30ff' or '\uff66' <= c <= '\uff9f' for c in letters)
    if language and language != 'ja' and kana and kana * 2 >= len(letters):
        return True
    # Stylized marks often decode as nonsense. Require weak recognition
    # plus unusual geometry, not just a short word or a missing bubble.
    angle = cv2.minAreaRect(poly.astype(np.float32))[2] % 90
    return bool(confidence < .75 and (18 <= angle <= 72 or min(w, h) >= width * .075))


def non_story(text, bounds, in_bubble):
    text = text.strip()
    if re.search(r'(?i)^(?:https?://|www\.|discord\.gg/|discord\.com/invite/|t\.me/)', text):
        return "watermark"
    if re.fullmatch(r'(?i)(?:@[\w.-]{3,}|[\w.-]+\.(?:com|org|net|io|gg|to|me)(?:/\S*)?)', text):
        return "watermark"
    if re.match(r'(?i)^(?:translated by\b|(?:scanlations?|credits|原作|作画)(?:$|\s*[:：\n]))', text):
        return "credits"
    if in_bubble:
        return None
    if re.match(r'(?i)^(?:translat(?:or|ion)|typesett(?:er|ing)|clean(?:er|ing)|proofread(?:er|ing)|redraw(?:er|ing)|quality check)(?:$|\s*[:：\n])', text):
        return "credits"
    if re.fullmatch(r'(?i)(?:[\w.-]{1,32})?(?:scans|scanlations|translations?)', text):
        return "credits"
    x, y, w, h = bounds
    if (y < .08 or y+h > .92) and w < .14 and h < .06 and re.fullmatch(r'[-–—·\s]*\d{1,4}[-–—·\s]*', text):
        return "page-number"
    return None


def classify(text, confidence, count):
    if confidence < .75 or not text.strip():
        return "uncertain"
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
        self.det = session('manga_det' if name in ('manga','hybrid') else 'det')
        self.rec = session('manga_rec' if manga else rec)
        if manga:
            chars = (ROOT / 'manga.txt').read_text(encoding='utf8').splitlines()
        else:
            chars = yaml.safe_load((ROOT / (rec + '.yml')).read_bytes())['PostProcess']['character_dict']
        self.alphabet = [""] + chars + [" "]

    def extract(self, data, direction='auto', language=''):
        with Image.open(io.BytesIO(data)) as page:
            if page.width * page.height > 24000000:
                raise ValueError("Page exceeds 24 megapixels")
            image = cv2.cvtColor(np.asarray(ImageOps.exif_transpose(page).convert('RGB')), cv2.COLOR_RGB2BGR)
        h, w = image.shape[:2]
        rtl = direction == 'rtl' or (direction == 'auto' and h < w*2.5)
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
                lines.append(((x,y,a,b), "", 0., poly))
                if len(lines) > 500:
                    raise ValueError("Too many regions")
        lines, owners = join_words(lines, bubble_ids(image,lines))
        retries = 8
        directions = {}
        for j, (bounds, _, _, poly) in enumerate(lines):
            x,y,a,b = bounds
            crop = image[y:y+b, x:x+a]
            text, score, retried = read_line(self.rec, self.alphabet, crop, retries > 0)
            retries -= retried
            angle = 0
            if crop.shape[0] > crop.shape[1] * 1.5 and len(directions) < 8:
                text, score, angle = vertical_direction(self.rec, self.alphabet, crop, text, score)
                directions[id(poly)] = angle
            lines[j] = (bounds, text, score, poly)
        effects = {id(line) for line, owner in zip(lines, owners) if is_effect(line, owner, language, w)}
        enclosed = {id(line) for line, owner in zip(lines, owners) if owner is not None}
        regions = []
        for block in group(lines, rtl, owners):
            # Do not suppress adjacent speech when a sound effect touches it.
            for effect in (False, True):
                subset = [line for line in block if (id(line) in effects) == effect]
                if subset:
                    item = region(len(regions)+1, subset, w, h, rtl)
                    votes = {directions.get(id(line[3]), 0) for line in subset} - {0}
                    if len(votes) == 1:
                        item['verticalAngle'] = votes.pop()
                    label = non_story(item['text'], item['bounds'], any(id(line) in enclosed for line in subset))
                    if label or effect:
                        item['type'] = label or 'effect'
                    regions.append(item)
        return dict(width=w, height=h, regions=regions, detectorVersion='ocr-7')
