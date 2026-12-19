import { paper } from "./translation-paper.js?v=1";
import { traceBubble, fitBubble } from "./bubble-shape.js?v=2";
const wrapped = new WeakMap();
export { comparePaper } from "./translation-paper.js?v=1";

let current, observer, frame, pixels;

// Estimate the available blank space without changing the source image.
function samplePage(image) {
    const scale = Math.min(1, 1100 / image.naturalWidth, 3200 / image.naturalHeight);
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
    const ctx = canvas.getContext("2d");
    ctx.drawImage(image, 0, 0, canvas.width, canvas.height);
    return ctx.getImageData(0, 0, canvas.width, canvas.height);
}

function shadeAt(pixels, x, y) {
    const i = (y * pixels.width + x) * 4;
    return (pixels.data[i] + pixels.data[i + 1] + pixels.data[i + 2]) / 3;
}

function intersect(a, b) {
    return a.x < b.r && a.r > b.x && a.y < b.b && a.b > b.y;
}

function fitInline(text, maxSize) {
    const fits = size => {
        text.style.fontSize = size + "px";
        return text.scrollHeight <= text.clientHeight && text.scrollWidth <= text.clientWidth;
    };
    if (fits(maxSize)) return;
    let low = 0, high = maxSize * 2;
    while (high - low > 1) {
        const mid = Math.floor((low + high) / 2);
        if (fits(mid / 2)) low = mid;
        else high = mid;
    }
    // Very small boxes can hit a browser's minimum font size. Fit the entire
    // block instead of clipping it or switching to a tappable ellipsis.
    if (!fits(Math.max(1, low / 2))) {
        const scale = Math.min(text.clientWidth / text.scrollWidth, text.clientHeight / text.scrollHeight);
        if (scale > 0) {
            text.style.width = text.clientWidth / scale + "px";
            text.style.height = text.clientHeight / scale + "px";
            text.style.transformOrigin = "top left";
            text.style.transform = "scale(" + scale + ")";
        }
    }
}

// Split overlapping OCR boxes along the axis that preserves more of both regions.
function separate(boxes) {
    const areas = boxes.map(box => ({...box}));
    areas.forEach((a, i) => {
        for (let j = i + 1; j < areas.length; j++) {
            const b = areas[j];
            if (!intersect(a, b)) continue;
            const dx = Math.abs(a.x+a.r-b.x-b.r) / (a.r-a.x+b.r-b.x);
            const dy = Math.abs(a.y+a.b-b.y-b.b) / (a.b-a.y+b.b-b.y);
            const [start, end] = dx > dy ? ["x","r"] : ["y","b"];
            const [first, last] = a[start]+a[end] <= b[start]+b[end] ? [a,b] : [b,a];
            const middle = (Math.max(first[start], last[start]) + Math.min(first[end], last[end])) / 2;
            first[end] = last[start] = middle;
        }
    });
    return areas;
}

// Match the long axes of the OCR lines, not the enclosing rectangle of the paragraph.
function lettering(box, bitmap) {
    const lines = JSON.parse(box.node.dataset.lines || "[]")
        .filter(line => line.length === 4)
        .map(line => line.map(([x,y]) => [x * bitmap.width, y * bitmap.height]));
    const fallback = (box.b-box.y) > 2.7*(box.r-box.x) && !lines.length ? Math.PI/2 : 0;
    let xx = 0, xy = 0, weight = 0;
    for (const [a,b,c] of lines) {
        const u = [b[0]-a[0], b[1]-a[1]], v = [c[0]-b[0], c[1]-b[1]];
        const [long, short] = [u,v].sort((p,q) => Math.hypot(...q) - Math.hypot(...p));
        const length = Math.hypot(...long);
        if (length < 1.35 * Math.hypot(...short)) continue;
        // Double-angle mean treats opposite corners as the same baseline.
        const theta = 2 * Math.atan2(long[1],long[0]);
        xx += length * Math.cos(theta);
        xy += length * Math.sin(theta);
        weight += length;
    }
    const angle = weight && Math.hypot(xx,xy) > .9 * weight ? Math.atan2(xy,xx)/2 : fallback;
    if (Math.abs(angle) < .09) return null;
    if (Math.abs(angle) > 1.4) {
        if (box.b-box.y < 1.65*(box.r-box.x)) return null;
        return {angle: Math.PI/2, w: box.b-box.y, h: box.r-box.x};
    }
    const cos = Math.cos(angle), sin = Math.sin(angle);
    const points = lines.flat();
    const span = values => Math.max(...values) - Math.min(...values);
    const w = span(points.map(([x,y]) => x*cos + y*sin));
    const h = span(points.map(([x,y]) => y*cos - x*sin));
    if (w < 1 || h < 1) return null;
    // Contain skewed, multi-line detections within their original footprint.
    const scale = Math.min(1, (box.r-box.x)/(w*cos+h*Math.abs(sin)),
        (box.b-box.y)/(h*cos+w*Math.abs(sin)));
    return {angle, w: w*scale, h: h*scale};
}

function orientReader(text, rotation, sx, sy, verticalScript) {
    const { angle, w, h } = rotation;
    if (verticalScript && angle === Math.PI/2) {
        text.classList.add('upright');
        return;
    }
    const width = w*sx, height = h*sy;
    text.style.inset = 'auto';
    text.style.left = 'calc(50% - ' + width/2 + 'px)';
    text.style.top = 'calc(50% - ' + height/2 + 'px)';
    text.style.width = width + 'px';
    text.style.height = height + 'px';
    text.style.rotate = angle + 'rad';
}

function layout(minimumOnly = false, currentPage = current, image = currentPage?.querySelector("img"), inlineAll = false) {
    const current = currentPage;
    if (!image?.naturalWidth || !current.clientWidth) return;
    const reader = currentPage.classList.contains("translated-layer");
    const bitmap = reader ? samplePage(image) : (pixels ??= samplePage(image));
    const shade = (x,y) => shadeAt(bitmap,x,y);
    const {width, height} = bitmap;
    const boxes = Array.from(current.querySelectorAll(".sample"), node => {
        const x = parseFloat(node.style.left) * width / 100;
        const y = parseFloat(node.style.top) * height / 100;
        return {node, x: Math.floor(x), y: Math.floor(y),
            r: Math.ceil(x + parseFloat(node.style.width)*width/100),
            b: Math.ceil(y + parseFloat(node.style.height)*height/100)};
    });
    // A compact expansion button behind a navigation strip would be unreachable.
    const strip = currentPage.parentElement?.querySelector(".reader-page-hit-area");
    const edge = strip ? strip.offsetWidth * width / currentPage.clientWidth : 0;
    const atEdge = box => edge > 0 && (box.x < edge || box.r > width - edge);
    const occupied = reader ? separate(boxes) : boxes.slice();
    boxes.forEach((box, i) => {
        const overlap = boxes.some((other,j) => j !== i && intersect(box,other));
        let rotation = reader && !overlap ? lettering(box, bitmap) : null;
        const inline = inlineAll || atEdge(box) || (reader && !overlap);
        const text = box.node.querySelector(".translation");
        if (!text) {
            box.node.classList.remove("compact");
            delete box.node.dataset.reason;
            return;
        }
        const area = {...occupied[i]};
        area.originalBox=box;
        let light = 0, total = 0;
        for (let y=box.y; y<box.b; y+=2)
            for (let x=box.x; x<box.r; x+=2) {
                if (shade(x,y) > 128) light++;
                total++;
            }
        const dark = light < total/2;
        const blank = (x,y) => dark ? shade(x,y)<55 : shade(x,y)>205;
        // Avoid expanding text boxes into surrounding artwork.
        let clearEdges = 0;
        for (let x=box.x; x<box.r; x++)
            clearEdges += blank(x,box.y) + blank(x,box.b-1);
        for (let y=box.y; y<box.b; y++)
            clearEdges += blank(box.x,y) + blank(box.r-1,y);
        const textured = clearEdges < .85 * 2 * (box.r-box.x+box.b-box.y);
        // Approximate letter weight only on plain paper; artwork distorts ink density.
        if (reader && current.dataset.font === "adaptive" && !textured && total >= 64) {
            const ink = Math.min(light, total - light) / total;
            if (ink > .02 && ink < .16) text.style.fontWeight = "400";
        }
        if (!inline && (textured || occupied.some((other,j)=>j!==i && intersect(box,other)))) {
            box.node.classList.add("compact");
            box.node.dataset.reason = textured ? "artwork" : "overlap";
            return;
        }
        // Grow only over clear strips; never consume another detected region.
        const margin = rotation || textured || (inline && overlap)
            ? 0 : Math.min(48, Math.round(Math.min(box.r-box.x,box.b-box.y)*.65));
        for (let step=0; step<margin; step++) {
            let changed = false;
            for (const edge of ["x","y","r","b"]) {
                const next = {...area};
                next[edge] += edge==="x" || edge==="y" ? -1 : 1;
                if (next.x<0 || next.y<0 || next.r>width || next.b>height ||
                    occupied.some((other,j) => j!==i && intersect(next,other))) continue;
                let clear = true;
                if (edge==="x" || edge==="r") {
                    for (let y=next.y; y<next.b; y++)
                        if (!blank(edge==="x" ? next.x : next.r-1,y)) { clear=false; break; }
                } else {
                    for (let x=next.x; x<next.r; x++)
                        if (!blank(x,edge==="y" ? next.y : next.b-1)) { clear=false; break; }
                }
                if (clear) { area[edge]=next[edge]; changed=true; }
            }
            if (!changed) break;
        }
        const sx = current.clientWidth / width, sy = current.clientHeight / height;
        text.style.inset = [(area.y-box.y)*sy,(box.r-area.r)*sx,(box.b-area.b)*sy,(area.x-box.x)*sx]
            .map(n=>n+"px").join(" ");
        text.classList.toggle("dark",dark);
        let size = minimumOnly ? 12 : Math.min(24, Math.max(14, Math.round(current.clientWidth / 42)));
        if (rotation?.angle === Math.PI/2 && current.lang !== 'ja') {
            // Measure at normal reading size without allowing mid-word breaks.
            text.style.fontSize = size + "px";
            text.style.overflowWrap = "normal";
            if (text.clientWidth >= 3.5 * size && text.scrollWidth <= text.clientWidth &&
                text.scrollHeight <= text.clientHeight) {
                rotation = null;
            } else if (box.node.dataset.verticalAngle === "-90") {
                rotation.angle = -Math.PI/2;
            }
            text.style.removeProperty("overflow-wrap");
        }
        const mode = current.dataset.background;
        if (reader && !rotation && !overlap && total && Math.max(light,total-light)>=total*.6) {
            const shape=traceBubble(bitmap,box,occupied.filter((_,j)=>j!==i),dark);
            if (shape) {
                const previous=text.style.cssText, original=text.textContent;
                const a=shape.bounds;
                text.style.inset=[(a.y-box.y)*sy,(box.r-a.r)*sx,(box.b-a.b)*sy,(a.x-box.x)*sx]
                    .map(n=>n+"px").join(" ");
                if (fitBubble(text,shape,sx,sy,size)) {
                    wrapped.set(text,{original,formatted:text.textContent});
                    text.dataset.paper="solid";
                    occupied[i]=a;
                    return;
                }
                text.style.cssText=previous;
            }
        }
        if (reader && (mode === "advanced" || mode === "adaptive")) {
            try {
                const result = paper(image,{...area,width,height},rotation,JSON.parse(box.node.dataset.lines || "[]"),mode==="advanced");
                text.dataset.paper = result.kind;
                text.style.background = result.background;
                text.classList.toggle("dark",result.dark);
            } catch {
                text.dataset.paper = "classic";
            }
        }
        if (rotation) orientReader(text, rotation, sx, sy, current.lang === 'ja');
        box.node.classList.remove("compact");
        if (inline) {
            fitInline(text, size);
            occupied[i] = area;
            return;
        }
        for (;size>=12;size--) {
            text.style.fontSize = size+"px";
            if (text.scrollHeight<=text.clientHeight && text.scrollWidth<=text.clientWidth) break;
        }
        if (size<12) {
            box.node.classList.add("compact");
            box.node.dataset.reason = "size";
        } else {
            delete box.node.dataset.reason;
            occupied[i]=area;
        }
    });
}

export function watchReader(layer) {
    if (!layer?.parentElement) return { stop() {} };
    const mobile = matchMedia("(max-width: 900px), (pointer: coarse)");
    const image = layer.parentElement.querySelector(".reader-page-image,.reader-page-image-vertical");
    const refresh = () => {
        if (!layer.isConnected) return;
        if (image?.naturalWidth && getComputedStyle(image).objectFit === "contain") {
            const scale = Math.min(image.clientWidth/image.naturalWidth, image.clientHeight/image.naturalHeight);
            const x = (image.clientWidth - image.naturalWidth*scale)/2;
            const y = (image.clientHeight - image.naturalHeight*scale)/2;
            layer.style.inset = y + "px " + x + "px";
        }
        const samples = layer.querySelectorAll(".sample");
        for (const node of samples) {
            node.disabled = mobile.matches;
            node.classList.remove("compact");
            delete node.dataset.reason;
            const text = node.querySelector(".translation");
            const saved=wrapped.get(text);
            if (saved && text.textContent===saved.formatted) text.firstChild.data=saved.original;
            wrapped.delete(text);
            delete text.dataset.paper;
            text.removeAttribute("style");
            text.classList.remove("upright", "dark");
        }
        if (!image?.naturalWidth || !layer.clientWidth || !layer.clientHeight) return;
        try { layout(false, layer, image, mobile.matches); }
        catch {
            for (const node of samples) {
                if (mobile.matches || layer.parentElement.querySelector(".reader-page-hit-area"))
                    fitInline(node.querySelector(".translation"), 14);
                else node.classList.add("compact");
            }
        }
    };
    const resize = new ResizeObserver(refresh);
    if (layer.dataset.font === "comic" || layer.dataset.font === "adaptive") {
        const weights = layer.dataset.font === "adaptive" ? [400, 700] : [700];
        const pending = weights.map(w => w + ' 14px "Comic Neue"').filter(font => !document.fonts.check(font));
        if (pending.length) Promise.allSettled(pending.map(font => document.fonts.load(font))).then(refresh);
    }
    resize.observe(layer.parentElement);
    if (image) resize.observe(image);
    mobile.addEventListener("change", refresh);
    image?.addEventListener("load", refresh);
    return { stop() {
        resize.disconnect();
        mobile.removeEventListener("change", refresh);
        image?.removeEventListener("load", refresh);
    } };
}

function schedule() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => layout());
}

export function fitZoom(page, previous) {
    if (current !== page || !page.querySelector("img")?.naturalWidth) return previous;
    const before = page.style.width;
    let best = 100, fewest = Infinity;
    try {
        for (let zoom=100; zoom<=300; zoom+=25) {
            page.style.width = zoom+"%";
            layout(true);
            const remaining = page.querySelectorAll('.compact[data-reason="size"]').length;
            if (remaining < fewest) { best = zoom; fewest = remaining; }
            if (!remaining) break;
        }
    } finally {
        page.style.width = before;
        schedule();
    }
    return best;
}

export function fit(page) {
    if (current !== page) {
        stop();
        current = page;
        observer = new ResizeObserver(schedule);
        observer.observe(page);
    }
    schedule();
}

export function stop() {
    current?.querySelectorAll(".sample.compact").forEach(node => {
        node.classList.remove("compact");
        delete node.dataset.reason;
    });
    observer?.disconnect();
    cancelAnimationFrame(frame);
    current = observer = pixels = null;
}
