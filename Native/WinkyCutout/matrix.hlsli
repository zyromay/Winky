// A 64 x 64 output tile per group with 128 threads (4 warps). Each lane accumulates
// two float4s for each of four rows. Stage 16 columns of A and 16 rows of B in shared memory.
groupshared float left[16][68];
groupshared float4 right[16][16];

float4 gelu(float4 v) {
    // Abramowitz and Stegun 7.1.26, maximum erf error 1.5e-7.
    float4 x = abs(v)*0.7071067811865475f;
    float4 t = rcp(1+0.3275911f*x);
    float4 p = ((((1.061405429f*t-1.453152027f)*t+1.421413741f)*t-0.284496736f)*t+0.254829592f)*t;
    return v*0.5f*(1+sign(v)*(1-p*exp(-x*x)));
}

float4 loadRow(uint mode, uint row, int2 xy, uint k, int2 tapOff, uint tapCh) {
    if (row >= count) return 0;
    if (mode == 0) return read4(src+row*p4+k);
    uint side = p9, c = p10, kernel = p11;
    if (mode == 1) {
        int2 p = xy + tapOff;
        if (any(p < 0) || any(p >= int(side))) return 0;
        return read4(src+(uint(p.y)*side+uint(p.x))*c+tapCh);
    }
    float4 rgb = 0;
    int step = kernel == 4 ? 4 : 1;
    int pad = kernel == 4 ? 0 : 1;
    uint width = side*step;
    [loop] for (uint j = 0; j < 4; ++j) {
        uint tap = (k+j)/3;
        int2 uv = xy*step+int2(tap%kernel,tap/kernel)-pad;
        if (k+j < p4 && all(uv >= 0) && all(uv < int(width)))
            rgb[j] = read(src+(uint(uv.y)*width+uint(uv.x))*3+(k+j)%3);
    }
    return rgb;
}

float4 loadWeights(uint k, uint n) {
    if (k >= p4 || n >= p3) return 0;
    uint address = p5+k*p3+n;
    if (n+4 <= p3) return weight4(address);
    float4 value = 0;
    [loop] for (uint j = 0; j < 4; ++j)
        if (n+j < p3) value[j] = weight(address+j);
    return value;
}

void storeRow(float4 v, uint row, uint n) {
    if (row >= count || n >= p3) return;
    uint address = dst+p13+row*p12+n;
    if (n+4 > p3) {
        // Only offset and modulation convolutions have partial vectors.
        [loop] for (uint j = 0; j < 4; ++j)
            if (n+j < p3) write(address+j, v[j]+weight(p6+n+j));
        return;
    }
    if ((p7&4) == 0) v += weight4(p6+n);
    if (p7 == 1) v = max(v, 0);
    if (p7 == 2) v = gelu(v);
    if (p7 == 3) v += read4(p8+row*p3+n);
    write4(address, v);
}

void multiply(uint group, uint lane, uint mode) {
    uint m = group/p14*64, n = group%p14*64;
    uint rowBase = (lane/8)*4, col = lane%8;
    float4 low[4], high[4];
    [unroll] for (uint t = 0; t < 4; ++t) low[t] = high[t] = 0;
    uint side = p9, c = p10, kernel = p11;
    int halfK = int(kernel/2);
    uint aBase = lane/4, b = (lane%4)*4;
    uint rBase = lane/16, sCol = lane%16;
    int2 xy0 = int2(0, 0), xy1 = int2(0, 0);
    if (mode != 0) {
        uint r0 = m + aBase, r1 = r0 + 32;
        xy0 = int2(r0 % side, r0 / side);
        xy1 = int2(r1 % side, r1 / side);
    }
    [loop] for (uint base = 0; base < p4; base += 16) {
        int2 tapOff = int2(0, 0);
        uint tapCh = 0;
        if (mode == 1) {
            uint tap = base / c;
            tapOff = int2(int(tap % kernel) - halfK, int(tap / kernel) - halfK);
            tapCh = (base % c) + b;
        }
        [loop] for (uint j = 0; j < 2; ++j) {
            uint a = aBase + j*32;
            int2 xy = j == 0 ? xy0 : xy1;
            float4 v = loadRow(mode, m+a, xy, base+b, tapOff, tapCh);
            left[b][a] = v.x;
            left[b+1][a] = v.y;
            left[b+2][a] = v.z;
            left[b+3][a] = v.w;
            uint r = rBase + j*8;
            right[r][sCol] = loadWeights(base+r, n+sCol*4);
        }
        GroupMemoryBarrierWithGroupSync();
        [loop] for (uint k = 0; k < 16; ++k) {
            float4 x = right[k][col], y = right[k][col+8];
            [unroll] for (uint a = 0; a < 4; ++a) {
                float v = left[k][rowBase+a];
                low[a] = mad(v, x, low[a]);
                high[a] = mad(v, y, high[a]);
            }
        }
        GroupMemoryBarrierWithGroupSync();
    }
    // Single storeRow call avoids epilogue code bloat and keeps cold driver compile fast.
    [loop] for (uint s = 0; s < 8; ++s) {
        uint i = s & 3;
        float4 v;
        if (s < 4) {
            v = i == 0 ? low[0] : i == 1 ? low[1] : i == 2 ? low[2] : low[3];
        } else {
            v = i == 0 ? high[0] : i == 1 ? high[1] : i == 2 ? high[2] : high[3];
        }
        storeRow(v, m + rowBase + i, n + col*4 + (s >= 4 ? 32 : 0));
    }
}

[numthreads(128,1,1)]
void Gemm(THREAD) {
    // All lanes take the same input path. Compile one PSO for all three layouts.
    uint mode = p11 == 1 ? 0 : (p10 == 3 ? 2 : 1);
    multiply(firstGroup+gid.x, lane, mode);
}
