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

function layout(minimumOnly = false, currentPage = current, image = currentPage?.querySelector("img")) {
    const current = currentPage;
    if (!image?.naturalWidth || !current.clientWidth) return;
    const bitmap = currentPage.classList.contains("translated-layer") ? samplePage(image) : (pixels ??= samplePage(image));
    const shade = (x,y) => shadeAt(bitmap,x,y);
    const {width, height} = bitmap;
    const boxes = Array.from(current.querySelectorAll(".sample"), node => {
        const x = parseFloat(node.style.left) * width / 100;
        const y = parseFloat(node.style.top) * height / 100;
        return {node, x: Math.floor(x), y: Math.floor(y),
            r: Math.ceil(x + parseFloat(node.style.width)*width/100),
            b: Math.ceil(y + parseFloat(node.style.height)*height/100)};
    });
    const occupied = boxes.slice();
    boxes.forEach((box, i) => {
        const text = box.node.querySelector(".translation");
        if (!text) {
            box.node.classList.remove("compact");
            delete box.node.dataset.reason;
            return;
        }
        const area = {...box};
        let light = 0, total = 0;
        for (let y=box.y; y<box.b; y+=2)
            for (let x=box.x; x<box.r; x+=2) {
                if (shade(x,y) > 128) light++;
                total++;
            }
        const dark = light < total/2;
        const blank = (x,y) => dark ? shade(x,y)<55 : shade(x,y)>205;
        // Text printed directly over artwork should not get an opaque backing.
        let clearEdges = 0;
        for (let x=box.x; x<box.r; x++)
            clearEdges += blank(x,box.y) + blank(x,box.b-1);
        for (let y=box.y; y<box.b; y++)
            clearEdges += blank(box.x,y) + blank(box.r-1,y);
        const textured = clearEdges < .85 * 2 * (box.r-box.x+box.b-box.y);
        if (textured || occupied.some((other,j)=>j!==i && intersect(box,other))) {
            box.node.classList.add("compact");
            box.node.dataset.reason = textured ? "artwork" : "overlap";
            return;
        }
        // Grow only over clear strips; never consume another detected region.
        const margin = Math.min(48, Math.round(Math.min(box.r-box.x,box.b-box.y)*.65));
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
        box.node.classList.remove("compact");
        let size = minimumOnly ? 12 : Math.min(24, Math.max(14, Math.round(current.clientWidth / 42)));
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
    const image = layer.parentElement.querySelector(".reader-page-image,.reader-page-image-vertical");
    const refresh = () => {
        if (!layer.isConnected || !image?.naturalWidth) return;
        try { layout(false, layer, image); }
        catch { layer.querySelectorAll(".sample").forEach(node=>node.classList.add("compact")); }
    };
    const resize = new ResizeObserver(refresh);
    resize.observe(layer);
    image?.addEventListener("load", refresh);
    return { stop() { resize.disconnect(); image?.removeEventListener("load", refresh); } };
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
