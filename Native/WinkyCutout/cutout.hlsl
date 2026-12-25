// Static NHWC kernels. Every address in the plan is in float elements.
// One bound raw UAV spans the arena. Explicit UAV barriers order dependent dispatches.
RWByteAddressBuffer arena : register(u0);
ByteAddressBuffer weights : register(t0);
cbuffer Dispatch : register(b0) {
    uint dst, src, count, p3;
    uint p4, p5, p6, p7;
    uint p8, p9, p10, p11;
    uint p12, p13, p14, firstGroup;
};

float read(uint i) { return asfloat(arena.Load(i*4)); }
float4 read4(uint i) { return asfloat(arena.Load4(i*4)); }
float weight(uint i) { return asfloat(weights.Load(i*4)); }
float4 weight4(uint i) { return asfloat(weights.Load4(i*4)); }
void write(uint i, float v) { arena.Store(i*4, asuint(v)); }
void write4(uint i, float4 v) { arena.Store4(i*4, asuint(v)); }

#define THREAD uint lane:SV_GroupIndex, uint3 gid:SV_GroupID
#define INDEX uint i = (firstGroup + gid.x)*128 + lane; if (i >= count) return

void Tiles(uint lane, uint3 gid) {
    INDEX;
    uint side = p3, tiles = 1024/side, channels = 3*tiles*tiles;
    uint c = i%channels, pos = i/channels;
    uint y = (c/tiles%tiles)*side + pos/side;
    uint x = (c%tiles)*side + pos%side;
    write(dst+i, read(src+((c/(tiles*tiles))*1024+y)*1024+x));
}

void Merge(uint lane, uint3 gid) {
    INDEX;
    uint side = p3, c = p4;
    uint pos = i/(4*c), quadrant = i/c%4;
    uint y = (pos/(side/2))*2 + quadrant%2;
    uint x = (pos%(side/2))*2 + quadrant/2;
    write(dst+i, read(src+(y*side+x)*c+i%c));
}

void Windows(uint lane, uint3 gid) {
    INDEX;
    uint side = p3, padded = p4, c = p5, t = i/c, w = t/49;
    uint y = (w/(padded/7)*7 + t%49/7 + p6)%padded;
    uint x = (w%(padded/7)*7 + t%7 + p6)%padded;
    float value = 0;
    if (y < side && x < side) value = read(src+(y*side+x)*c+i%c);
    write(dst+i, value);
}

void Unwindow(uint lane, uint3 gid) {
    INDEX;
    uint side = p3, padded = p4, c = p5, t = i/c;
    uint y = (t/side+padded-p6)%padded, x = (t%side+padded-p6)%padded;
    uint w = (y/7)*(padded/7)+x/7;
    write(dst+i, read(src+(w*49+y%7*7+x%7)*c+i%c)+read(p7+i));
}

void Add(uint lane, uint3 gid) {
    INDEX;
    write(dst+i, read(src+i) + read(p3+i));
}

void Gate(uint lane, uint3 gid) {
    INDEX;
    write(dst+i, read(src+i)/(1+exp(-read(p3+i/p4))));
}

void Join(uint lane, uint3 gid) {
    INDEX;
    uint c = i%p3;
    write(dst+(i/p3)*p4+p5+c, read(src+(p6 != 0 ? c : i)));
}

float4 interpolate(uint base, uint side, uint c, uint channel, float2 coords) {
    uint2 lo = min(uint2(coords), side-1), hi = min(lo+1, side-1);
    float2 f = coords-lo;
    base += channel;
    return lerp(lerp(read4(base+(lo.y*side+lo.x)*c), read4(base+(lo.y*side+hi.x)*c), f.x),
                lerp(read4(base+(hi.y*side+lo.x)*c), read4(base+(hi.y*side+hi.x)*c), f.x), f.y);
}

void Resize(uint lane, uint3 gid) {
    INDEX;
    uint t = i/p5;
    float2 xy = float2(t%p4, t/p4)*float(p3-1)/float(p4-1);
    uint2 lo = min(uint2(xy), p3-1), hi = min(lo+1, p3-1);
    float2 f = xy-lo;
    uint b = src+i%p5;
    float a = lerp(read(b+(lo.y*p3+lo.x)*p5), read(b+(lo.y*p3+hi.x)*p5), f.x);
    float d = lerp(read(b+(hi.y*p3+lo.x)*p5), read(b+(hi.y*p3+hi.x)*p5), f.x);
    write(dst+i, lerp(a, d, f.y));
}

groupshared float sums[128];

float reduce(float v, uint lane, uint length) {
    sums[lane] = v;
    GroupMemoryBarrierWithGroupSync();
    for (uint step = length/2; step != 0; step /= 2) {
        if (lane < step) sums[lane] += sums[lane+step];
        GroupMemoryBarrierWithGroupSync();
    }
    float total = sums[0];
    GroupMemoryBarrierWithGroupSync();
    return total;
}

[numthreads(128,1,1)]
void Pool(THREAD) {
    uint c = firstGroup+gid.x;
    float v = 0;
    for (uint j = lane; j < count; j += 128) v += read(src+j*64+c);
    float total = reduce(v, lane, 128);
    if (lane == 0) write(dst+c, total/count);
}

[numthreads(32,1,1)]
void Norm(THREAD) {
    uint offset = (firstGroup+gid.x)*count;
    float s = 0;
    for (uint j = lane; j < count; j += 32) s += read(src+offset+j);
    float mean = reduce(s, lane, 32)/count;
    float sq = 0;
    for (uint k = lane; k < count; k += 32) {
        float v = read(src+offset+k)-mean;
        sq = mad(v, v, sq);
    }
    float inv = rsqrt(reduce(sq, lane, 32)/count+1e-5);
    for (uint col = lane; col < count; col += 32)
        write(dst+offset+col, (read(src+offset+col)-mean)*inv*weight(p3+col)+weight(p4+col));
}

// One group per 7x7 window and attention head. The last window in each
// dimension straddles the cyclic shift. Its last three tokens form a separate region.
groupshared float4 keys[49*8], values[49*8];
groupshared float scores[49*64];

[numthreads(64,1,1)]
void Attention(THREAD) {
    uint batch = firstGroup+gid.x, head = batch%count, win = batch/count;
    uint c = count*32, base = src+win*49*3*c+head*32;
    for (uint q = lane; q < 49*8; q += 64) {
        uint address = base+(q/8)*3*c+(q%8)*4;
        keys[q] = read4(address+c);
        values[q] = read4(address+2*c);
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane >= 49) return;
    float4 query[8];
    [unroll] for (uint u = 0; u < 8; ++u)
        query[u] = read4(base+lane*3*c+u*4)*0.1767766952966369f;
    float peak = -3.4e38f;
    [loop] for (uint j = 0; j < 49; ++j) {
        float v = 0;
        [unroll] for (uint k = 0; k < 8; ++k)
            v += dot(query[k], keys[j*8+k]);
        v += weight(p4+(head*49+lane)*49+j);
        bool wrapY = win/p3 == p3-1 && ((lane/7 >= 4) != (j/7 >= 4));
        bool wrapX = win%p3 == p3-1 && ((lane%7 >= 4) != (j%7 >= 4));
        if (p5 != 0 && (wrapY || wrapX)) v -= 100;
        peak = max(peak, v);
        scores[j*64+lane] = v;
    }
    float4 mixed[8];
    [unroll] for (uint a = 0; a < 8; ++a) mixed[a] = 0;
    float sum = 0;
    [loop] for (uint t = 0; t < 49; ++t) {
        float e = exp(scores[t*64+lane]-peak);
        sum += e;
        [unroll] for (uint b = 0; b < 8; ++b) mixed[b] = mad(values[t*8+b], e, mixed[b]);
    }
    [unroll] for (uint z = 0; z < 8; ++z)
        write4(dst+(win*49+lane)*c+head*32+z*4, mixed[z]/sum);
}

void Point(uint lane, uint3 gid) {
    INDEX;
    uint col = i%p4, row = i/p4;
    float acc = 0;
    for (uint k = 0; k < p3; ++k) acc = mad(read(src+row*p3+k), weight(p5+k*p4+col), acc);
    write(dst+i, acc+weight(p6+col));
}

float4 samplePixel(int2 xy, uint side, uint ch) {
    if (any(xy < 0) || any(xy >= int(side))) return 0;
    return read4(src+(uint(xy.y)*side+uint(xy.x))*64+ch);
}

// Gather grid offsets, align_corners bilinear sampling with zero padding,
// sigmoid modulation and the im2col for the following convolution in one pass.
[numthreads(128,1,1)]
void Sample(THREAD) {
    uint local = (firstGroup+gid.x)*8+lane/16, ch = (lane%16)*4;
    uint side = count, taps = p3*p3, tap = local%taps;
    uint pos = p4+local/taps, entry = pos*taps+tap;
    float2 offset = asfloat(arena.Load2((p6+entry*2)*4)).yx;
    float2 xy = float2(pos%side+tap%p3, pos/side+tap/p3) - (p3/2) + offset;
    // Keep the normalization round-trip from the ONNX graph.
    precise float2 grid = xy*(2.0f/(side-1))-1.0f;
    xy = clamp((grid+1.0f)*0.5f*(side-1), -1.0f, float(side));
    int2 lo = int2(floor(xy));
    float2 f = xy-float2(lo);
    float4 top = lerp(samplePixel(lo,side,ch),samplePixel(lo+int2(1,0),side,ch),f.x);
    float4 bottom = lerp(samplePixel(lo+int2(0,1),side,ch),samplePixel(lo+1,side,ch),f.x);
    write4(dst+local*64+ch, lerp(top,bottom,f.y)*(2.0f/(1+exp(-read(p5+entry)))));
}

[numthreads(64,1,1)]
void Output(THREAD) {
    uint pos = (firstGroup+gid.x)*64+lane;
    float2 xy = float2(pos%1024,pos/1024)*(255.0f/1023.0f);
    float v = 0;
    [loop] for (uint j = 0; j < 96; j += 4)
        v += dot(interpolate(src,256,96,j,xy), weight4(p3+j));
    [loop] for (uint k = 0; k < 24; k += 4)
        v += dot(read4(count+pos*24+k), weight4(p3+96+k));
    write(dst+pos, v+weight(p4));
}

// One uniform branch per dispatch replaces nine small pipeline objects.
[numthreads(128,1,1)]
void Element(THREAD) {
    switch (p14) {
    case 0: Tiles(lane, gid); break;
    case 1: Merge(lane, gid); break;
    case 2: Windows(lane, gid); break;
    case 3: Unwindow(lane, gid); break;
    case 4: Add(lane, gid); break;
    case 5: Gate(lane, gid); break;
    case 6: Join(lane, gid); break;
    case 7: Resize(lane, gid); break;
    case 8: Point(lane, gid); break;
    }
}

#include "matrix.hlsli"
