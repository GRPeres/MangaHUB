// Work in local lettering coordinates, including any safe margin from layout.
function crop(image, area, rotation, lines) {
    const w = rotation?.w ?? area.r-area.x, h = rotation?.h ?? area.b-area.y;
    const scale = Math.min(1, 512/Math.max(w,h));
    const canvas = document.createElement('canvas');
    const width = canvas.width = Math.max(1, Math.round(w*scale));
    const height = canvas.height = Math.max(1, Math.round(h*scale));
    const ctx = canvas.getContext('2d', {willReadFrequently:true});
    ctx.translate(width/2,height/2);
    ctx.scale(width/w,height/h);
    ctx.rotate(-(rotation?.angle ?? 0));
    ctx.translate(-(area.x+area.r)/2,-(area.y+area.b)/2);
    ctx.drawImage(image,0,0,area.width,area.height);
    const original = ctx.getImageData(0,0,width,height);
    let allowed;
    if (lines?.length) {
        ctx.save();
        ctx.resetTransform();
        ctx.clearRect(0,0,width,height);
        ctx.restore();
        for (const line of lines) {
            ctx.beginPath();
            for (const [x,y] of line) ctx.lineTo(x*area.width,y*area.height);
            ctx.fill();
        }
        allowed = ctx.getImageData(0,0,width,height).data;
    }
    ctx.resetTransform();
    ctx.putImageData(original,0,0);
    return {canvas,ctx,original,allowed,width,height};
}

const brightness = (d,i) => (d[i]*3+d[i+1]*6+d[i+2])/10;
const rgb = c => 'rgb('+c.join(',')+')';

// Find narrow contrasting strokes with similar neighbors on opposite sides.
// Reject connected panel borders, large illustrations and isolated speckles.
function letteringMask(gray,w,h,allowed) {
    const mask = new Uint8Array(gray.length), queue = new Int32Array(gray.length);
    const reach = Math.min(8, Math.max(2, Math.round(Math.min(w,h)/8)));
    for (let i=0;i<gray.length;i++) {
        if (allowed && !allowed[4*i+3]) continue;
        const x=i%w;
        for (let r=1;r<=reach;r++) {
            const across = x>=r && x+r<w && Math.abs(gray[i-r]-gray[i+r])<42 &&
                Math.abs(gray[i]-(gray[i-r]+gray[i+r])/2)>65;
            const down = i>=r*w && i+r*w<gray.length && Math.abs(gray[i-r*w]-gray[i+r*w])<42 &&
                Math.abs(gray[i]-(gray[i-r*w]+gray[i+r*w])/2)>65;
            if (across || down) { mask[i]=1; break; }
        }
    }
    let components=0, ink=0;
    for (let i=0;i<mask.length;i++) {
        if (mask[i]!==1) continue;
        let end=1, left=w, right=0, top=h, bottom=0;
        queue[0]=i;
        mask[i]=2;
        for (let n=0;n<end;n++) {
            const p=queue[n], x=p%w, y=Math.floor(p/w);
            left=Math.min(left,x); right=Math.max(right,x);
            top=Math.min(top,y); bottom=Math.max(bottom,y);
            for (const q of [p-w,p+w,x?p-1:-1,x<w-1?p+1:-1]) {
                if (mask[q]===1) { mask[q]=2; queue[end++]=q; }
            }
        }
        if (end<4 || right-left> .8*w || bottom-top> .9*h || end>gray.length*.12) continue;
        components++;
        ink+=end;
        for (let n=0;n<end;n++) mask[queue[n]]=3;
    }
    // Include antialiasing, but don't feed original ink into reconstruction.
    const expanded = new Uint8Array(mask.length);
    for (let i=0;i<mask.length;i++) if (mask[i]===3) {
        for (let y=-1;y<=1;y++) for (let x=-1;x<=1;x++)
            if (i%w+x>=0 && i%w+x<w) expanded[i+y*w+x]=1;
    }
    return {mask:expanded, reliable:components>=2 && ink>.004*w*h && ink<.32*w*h};
}

// Grow neighboring colors inward in layers, smoothing only repaired pixels.
function restore(data,mask,w,h) {
    const output = new Uint8ClampedArray(data);
    const distance = new Uint16Array(mask);
    const queue = new Int32Array(mask.length);
    let end=0;
    const neighbors = i => [i-w,i+w,i%w?i-1:-1,i%w<w-1?i+1:-1];
    for (let i=0;i<mask.length;i++) if (mask[i] && neighbors(i).some(j=>mask[j]===0)) {
        queue[end++]=i;
        distance[i]=2;
    }
    for (let n=0;n<end;n++) {
        const i=queue[n], sum=[0,0,0];
        let count=0;
        for (const j of neighbors(i)) {
            if (distance[j]===1) { distance[j]=distance[i]+1; queue[end++]=j; }
            if (distance[j]<distance[i]) {
                count++;
                for (let k=0;k<3;k++) sum[k]+=output[4*j+k];
            }
        }
        for (let k=0;k<3;k++) output[4*i+k]=sum[k]/count;
    }
    const smooth = output.slice();
    for (let n=0;n<end;n++) {
        const i=queue[n], adjacent=neighbors(i).filter(j=>j>=0 && j<w*h);
        for (let k=0;k<3;k++)
            smooth[4*i+k]=adjacent.reduce((v,j)=>v+output[4*j+k],output[4*i+k])/(adjacent.length+1);
    }
    return smooth;
}

function reconstruct(tile,advanced) {
    const {width:w,height:h,original,allowed,ctx}=tile;
    const d=original.data, size=w*h, gray=new Uint8Array(size);
    const bins=new Uint32Array(4096);
    let white=0,black=0,light=0,peak=0;
    for (let i=0;i<size;i++) {
        const p=i*4, r=d[p],g=d[p+1],b=d[p+2];
        gray[i]=brightness(d,p);
        light+=gray[i]>128;
        white+=Math.min(r,g,b)>=230;
        black+=Math.max(r,g,b)<=25;
        const bin=((r>>4)<<8)|((g>>4)<<4)|(b>>4);
        bins[bin]++;
        if (bins[bin]>bins[peak]) peak=bin;
    }
    const dark=light<size/2;
    const solid=(color,kind) => {
        ctx.fillStyle=rgb(color);
        ctx.fillRect(0,0,w,h);
        return {kind,dark:brightness(color,0)<128,color:rgb(color)};
    };
    const fallback=()=>solid(dark?[0,0,0]:[255,255,255],'classic');
    if (white>=size*.6 || black>=size*.6 || size<64) return fallback();
    const center=[(peak>>8)*16+8,((peak>>4)&15)*16+8,(peak&15)*16+8];
    let count=0;
    const sum=[0,0,0];
    for (let p=0;p<d.length;p+=4) {
        if (Math.max(Math.abs(d[p]-center[0]),Math.abs(d[p+1]-center[1]),Math.abs(d[p+2]-center[2]))>18) continue;
        count++;
        for (let k=0;k<3;k++) sum[k]+=d[p+k];
    }
    if (count>=size*.6) return solid(sum.map(v=>Math.round(v/count)),'solid');
    const {mask,reliable}=letteringMask(gray,w,h,allowed);
    tile.mask=mask;
    // Fit a two-dimensional gradient to unmasked samples, including diagonal ramps.
    const planes=[[0,0,0],[0,0,0],[0,0,0]];
    let n=0,xs=0,ys=0,xx=0,xy=0,yy=0;
    for (let i=0;i<size;i++) {
        if (mask[i]) continue;
        const x=i%w,y=Math.floor(i/w);
        n++; xs+=x; ys+=y; xx+=x*x; xy+=x*y; yy+=y*y;
        for (let k=0;k<3;k++) {
            const v=d[i*4+k], p=planes[k];
            p[0]+=v; p[1]+=v*x; p[2]+=v*y;
        }
    }
    if (n<size*.45) return fallback();
    xx-=xs*xs/n; xy-=xs*ys/n; yy-=ys*ys/n;
    const det=xx*yy-xy*xy;
    if (det<=0) return fallback();
    for (const p of planes) {
        const x=p[1]-p[0]*xs/n, y=p[2]-p[0]*ys/n;
        p[1]=(x*yy-y*xy)/det; p[2]=(y*xx-x*xy)/det;
        p[0]=(p[0]-xs*p[1]-ys*p[2])/n;
    }
    const ramp=original.data.slice();
    let errors=0;
    for (let i=0;i<size;i++) {
        let delta=0;
        for (let k=0;k<3;k++) {
            const p=planes[k], j=4*i+k;
            ramp[j]=p[0]+p[1]*(i%w)+p[2]*Math.floor(i/w);
            delta=Math.max(delta,Math.abs(ramp[j]-d[j]));
        }
        if (!mask[i] && delta>18) errors++;
    }
    const gradient=errors<n*.08;
    if (!gradient && (!advanced || !reliable)) return fallback();
    ctx.putImageData(new ImageData(gradient?ramp:restore(d,mask,w,h),w,h),0,0);
    return {kind:gradient?'gradient':'artwork',dark};
}

export function paper(image,area,rotation,lines,advanced) {
    const tile=crop(image,area,rotation,lines);
    const result=reconstruct(tile,advanced);
    return {...result, background:result.color || 'url("'+tile.canvas.toDataURL()+'") center/100% 100% no-repeat'};
}

export function comparePaper(page,preview,bounds,lines) {
    const image=page?.querySelector('img');
    if (!image || !preview) return;
    if (!image.naturalWidth) {
        image.onload=()=> {
            if (preview.isConnected) comparePaper(page,preview,bounds,lines);
        };
        return;
    }
    const key=JSON.stringify([bounds,lines]);
    if (preview.paperImage===image && preview.paperKey===key) return;
    preview.paperImage=image;
    preview.paperKey=key;
    const width=image.naturalWidth,height=image.naturalHeight;
    const [x,y,w,h]=bounds;
    const tile=crop(image,{x:x*width,y:y*height,r:(x+w)*width,b:(y+h)*height,width,height},null,lines);
    reconstruct(tile,true);
    preview.width=tile.width*3;
    preview.height=tile.height;
    const ctx=preview.getContext('2d');
    ctx.putImageData(tile.original,0,0);
    ctx.drawImage(tile.canvas,2*tile.width,0);
    const mask=tile.mask || letteringMask(Uint8Array.from({length:tile.width*tile.height},(_,i)=>brightness(tile.original.data,4*i)),
        tile.width,tile.height,tile.allowed).mask;
    const pixels=tile.original.data;
    for (let i=0;i<mask.length;i++) pixels.fill(mask[i]?255:0,4*i,4*i+3);
    ctx.putImageData(tile.original,tile.width,0);
}
