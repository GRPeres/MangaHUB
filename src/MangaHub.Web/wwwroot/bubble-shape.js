// Measure cross-sections of connected paper, ignoring holes left by letters.
// Cut only in a clear gap with three narrow slices between wider lobes.
function findNeck(box, other, seen, width, height, x0, y0) {
    for (const vertical of [true,false]) {
        const start=vertical?"y":"x", stop=vertical?"b":"r", origin=vertical?y0:x0;
        const first=box[start]<other[start]?box:other, last=first===box?other:box;
        const a=first[stop]-origin, b=last[start]-origin;
        if (b-a<3 || a<1 || b>=(vertical?height:width)) continue;
        const widths=new Int32Array(vertical?height:width);
        const cross=vertical?width:height;
        for (let i=0;i<widths.length;i++) {
            let lo=cross,hi=-1;
            for (let j=0;j<cross;j++) {
                if (seen[vertical?i*width+j:j*width+i]!==2) continue;
                lo=Math.min(lo,j); hi=j;
            }
            widths[i]=Math.max(0,hi-lo+1);
        }
        const limit=.55*Math.min(Math.max(...widths.subarray(0,a)),Math.max(...widths.subarray(b)));
        let best=Infinity, cut;
        for (let i=a+1;i<b-1;i++) {
            const span=Math.max(widths[i-1],widths[i],widths[i+1]);
            const cost=span+Math.abs(i-(a+b)/2)/widths.length;
            if (span>0 && span<=limit && cost<best) { best=cost; cut=i+origin; }
        }
        if (cut!==undefined) return {vertical,cut};
    }
}

export function traceBubble(bitmap, box, neighbors, dark, split=null) {
    const w = box.r-box.x, h = box.b-box.y;
    const pad = Math.min(130, Math.ceil(Math.max(w,h)*.9));
    const x0 = Math.max(0,box.x-pad), y0 = Math.max(0,box.y-pad);
    const width = Math.min(bitmap.width,box.r+pad)-x0;
    const height = Math.min(bitmap.height,box.b+pad)-y0;
    if (Math.min(w,h)<6 || width*height>300000) return;
    const paper = index => {
        const i = ((y0+Math.floor(index/width))*bitmap.width+x0+index%width)*4;
        const d = bitmap.data;
        return dark ? Math.max(d[i],d[i+1],d[i+2])<32 : Math.min(d[i],d[i+1],d[i+2])>223;
    };
    let seed = -1;
    for (let x=box.x; x<box.r; x++) {
        const index = (box.y-y0)*width+x-x0;
        if (paper(index)) { seed=index; break; }
    }
    if (seed<0) return;
    const seen = new Uint8Array(width*height);
    const queue = new Int32Array(width*height);
    let end=0, top=height, bottom=0;
    const left = new Int32Array(height).fill(width), right = new Int32Array(height);
    function visit(i) {
        if (seen[i]) return;
        seen[i]=1;
        if (split && (split.vertical ? Math.floor(i/width)+y0 : i%width+x0)===split.cut) return;
        if (paper(i)) { seen[i]=2; queue[end++]=i; }
    }
    visit(seed);
    let open=false;
    for (let k=0;k<end;k++) {
        const i=queue[k], x=i%width, y=Math.floor(i/width);
        if (end>(split?8:16)*w*h) return;
        if (!x || !y || x===width-1 || y===height-1) { open=true; continue; }
        left[y]=Math.min(left[y],x);
        right[y]=Math.max(right[y],x+1);
        top=Math.min(top,y);
        bottom=Math.max(bottom,y+1);
        visit(i-1); visit(i+1); visit(i-width); visit(i+width);
    }
    if (!split) {
        for (const other of neighbors) {
            const n=other.originalBox ?? other;
            let connected=false;
            for (let y=Math.max(0,n.y-y0);y<Math.min(height,n.b-y0) && !connected;y++)
                for (let x=Math.max(0,n.x-x0);x<Math.min(width,n.r-x0);x++)
                    if (seen[y*width+x]===2) { connected=true; break; }
            if (!connected) continue;
            const neck=findNeck(box,n,seen,width,height,x0,y0);
            if (!neck) return;
            return traceBubble(bitmap,box,neighbors,dark,neck);
        }
    }
    if (open || end>8*w*h) return;
    // Bridge isolated ink only near the original lettering, not artwork.
    const bleed = Math.min(14,Math.ceil(Math.min(w,h)*.25));
    let area=0, xMin=width, xMax=0;
    for (let y=top;y<bottom;y++) {
        const l=left[y], r=right[y], py=y+y0;
        if (py>=box.y && py<box.b && (l+x0>box.x || r+x0<box.r)) return;
        for (let x=l;x<r;x++) {
            if (seen[y*width+x]!==2 && (x+x0<box.x-bleed || x+x0>=box.r+bleed ||
                py<box.y-bleed || py>=box.b+bleed)) return;
        }
        area+=r-l;
        xMin=Math.min(xMin,l); xMax=Math.max(xMax,r);
    }
    if (top+y0>=box.y || bottom+y0<=box.b || end<area*.6 ||
        area<.62*(xMax-xMin)*(bottom-top)) return;
    const bounds={x:x0+xMin,r:x0+xMax,y:y0+top,b:y0+bottom,originalBox:box};
    if (neighbors.some(n=>n.x<bounds.r && n.r>bounds.x && n.y<bounds.b && n.b>bounds.y)) return;
    return {bounds, rows:Array.from({length:bottom-top},(_,i)=>
        [left[top+i]-xMin,right[top+i]-xMin])};
}

// Measure actual browser glyphs, including the selected comic font. Try
// progressively narrower lines at the tips of the bubble.
export function fitBubble(text, shape, sx, sy, maximum) {
    const {rows,bounds}=shape;
    const width=bounds.r-bounds.x;
    const node=text.firstChild;
    if (!node || node.nodeType!==Node.TEXT_NODE || text.childNodes.length!==1) return false;
    const original=node.data, words=original.trim().split(/\s+/);
    if (!words.length || words.length>100) return false;
    const ctx=document.createElement("canvas").getContext("2d");
    const css=getComputedStyle(text);
    const caps=css.textTransform==="uppercase";
    const center=width/2;
    text.style.whiteSpace="pre";
    text.style.textWrap="nowrap";
    const range=document.createRange();
    function space(start,stop) {
        let radius=center;
        for (let y=Math.floor(start/sy);y<Math.ceil(stop/sy);y++) {
            if (!rows[y]) return 0;
            radius=Math.min(radius,center-rows[y][0],rows[y][1]-center);
        }
        return radius*2*sx-5;
    }
    for (let size=maximum;size>=Math.max(7,maximum*.55);size--) {
        text.style.fontSize=size+"px";
        ctx.font=css.fontWeight+" "+size+"px "+css.fontFamily;
        const line=parseFloat(css.lineHeight);
        const widths=words.map(word=>ctx.measureText(caps?word.toUpperCase():word).width);
        const gap=ctx.measureText(" ").width;
        const limit=Math.min(words.length,Math.floor((rows.length*sy-6)/line));
        for (let count=1;count<=limit;count++) {
            const start=(rows.length*sy-line*count)/2;
            const lines=[];
            let index=0;
            for (let i=0;i<count;i++) {
                let remaining=space(start+i*line,start+(i+1)*line);
                const first=index;
                while(index<words.length-(count-i-1) && widths[index]<=remaining) {
                    remaining-=widths[index++]+gap;
                }
                if (first===index) break;
                lines.push(words.slice(first,index).join(" "));
            }
            if (index!==words.length) continue;
            node.data=lines.join("\n");
            range.selectNodeContents(text);
            const rect=text.getBoundingClientRect();
            if (![...range.getClientRects()].every(r=>!r.width ||
                r.width<=space(r.top-rect.top,r.bottom-rect.top))) continue;
            const points=rows.map(([l],i)=>l*sx+"px "+i*sy+"px");
            for (let i=rows.length-1;i>=0;i--) points.push(rows[i][1]*sx+"px "+i*sy+"px");
            text.style.clipPath="polygon("+points.join(",")+")";
            text.style.borderRadius="0";
            text.style.pointerEvents="none";
            return true;
        }
    }
    node.data=original;
    return false;
}
