#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <cstdio>
#include <cstdlib>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <algorithm>
#include <string>
#include <unordered_map>
#include <vector>

#include "onnx_reader.hpp"
#include "shaders_dxil.h"

using onnx_reader::Tensor;
using onnx_reader::f32_to_f16;

static void set_err(char* buf, int len, const std::string& msg) {
    if (!buf || len <= 0) return;
    size_t n = std::min<size_t>(msg.size(), size_t(len - 1));
    memcpy(buf, msg.data(), n);
    buf[n] = '\0';
}

static bool create_high_perf_device(ID3D12Device** outDev, std::string& err) {
    IDXGIFactory6* factory = nullptr;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) { err = "CreateDXGIFactory1 failed"; return false; }
    IDXGIAdapter1* adapter = nullptr;
    hr = factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&adapter));
    factory->Release();
    if (FAILED(hr) || !adapter) { err = "No high-performance DXGI adapter"; return false; }

    ID3D12Device* dev = nullptr;
    hr = D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&dev));
    adapter->Release();
    if (FAILED(hr) || !dev) { err = "D3D12CreateDevice failed"; return false; }

    D3D12_FEATURE_DATA_D3D12_OPTIONS4 opt4{};
    hr = dev->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS4, &opt4, sizeof(opt4));
    if (FAILED(hr) || !opt4.Native16BitShaderOpsSupported) {
        dev->Release();
        err = "Native16BitShaderOpsSupported is FALSE";
        return false;
    }

    D3D12_FEATURE_DATA_SHADER_MODEL sm{ D3D_SHADER_MODEL_6_2 };
    hr = dev->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm));
    if (FAILED(hr) || sm.HighestShaderModel < D3D_SHADER_MODEL_6_2) {
        dev->Release();
        err = "Shader Model 6.2 not supported";
        return false;
    }

    *outDev = dev;
    return true;
}

static ID3D12Resource* create_buf(ID3D12Device* dev, UINT64 size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_FLAGS flags, D3D12_RESOURCE_STATES state) {
    D3D12_HEAP_PROPERTIES hp{}; hp.Type = heap;
    D3D12_RESOURCE_DESC rd{};
    rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    rd.Width = std::max<UINT64>(size, 256);
    rd.Height = 1; rd.DepthOrArraySize = 1; rd.MipLevels = 1;
    rd.SampleDesc.Count = 1; rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR; rd.Flags = flags;
    ID3D12Resource* res = nullptr;
    if (FAILED(dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd, state, nullptr, IID_PPV_ARGS(&res))))
        return nullptr;
    return res;
}

// Winograd F(2x2, 3x3): U = G * g * G^T; input w_oihw [Co, Ci, 3, 3] -> output [16, Ci, Co]
static void winograd_transform(const float* w_oihw, int Ci, int Co, std::vector<float>& outU) {
    static const double G[4][3] = {
        { 1.0,  0.0, 0.0 },
        { 0.5,  0.5, 0.5 },
        { 0.5, -0.5, 0.5 },
        { 0.0,  0.0, 1.0 }
    };
    outU.assign(size_t(16) * Ci * Co, 0.0f);
    for (int co = 0; co < Co; co++) {
        for (int ci = 0; ci < Ci; ci++) {
            const float* g = w_oihw + (size_t(co) * Ci + ci) * 9;
            double tmp[4][3];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 3; j++)
                    tmp[i][j] = G[i][0] * g[0 * 3 + j] + G[i][1] * g[1 * 3 + j] + G[i][2] * g[2 * 3 + j];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    outU[(size_t(i * 4 + j) * Ci + ci) * Co + co] =
                        (float)(tmp[i][0] * G[j][0] + tmp[i][1] * G[j][1] + tmp[i][2] * G[j][2]);
        }
    }
}

struct DetailOffs { UINT64 a_u, a_b, b_u, b_b; };
struct BlockOffs {
    UINT64 dw_w, dw_b, val_w, val_b, gate_w, gate_b, down_w, down_b, loc_u, loc_b, mix_w, mix_b;
};

struct WinkyD3D12Engine {
    ID3D12Device* dev = nullptr;
    ID3D12CommandQueue* queue = nullptr;
    ID3D12RootSignature* rootSig = nullptr;
    ID3D12Fence* fence = nullptr;
    HANDLE ev = nullptr;
    UINT64 fenceVal = 0;
    bool gpuLost = false; // Device removed or unrecoverable submission error
    bool gpuHung = false; // WaitForSingleObject timed out: GPU may still be accessing buffers

    // Pre-recorded short command-list chunks for scale=4 and scale=2 (anti-TDR on slow iGPUs!)
    ID3D12CommandAllocator* allocX4 = nullptr;
    std::vector<ID3D12GraphicsCommandList*> cmdsX4;
    ID3D12CommandAllocator* allocX2 = nullptr;
    std::vector<ID3D12GraphicsCommandList*> cmdsX2;

    // PSOs
    ID3D12PipelineState *psoHead = nullptr, *psoDw = nullptr, *psoGate = nullptr;
    ID3D12PipelineState *psoGemmRes = nullptr, *psoWinoGemm = nullptr, *psoGemmBias = nullptr, *psoWinoGemmSm = nullptr;
    ID3D12PipelineState *psoWinoIn = nullptr, *psoWinoOutRelu = nullptr, *psoWinoOutRes = nullptr, *psoWinoOutPs2 = nullptr;
    ID3D12PipelineState *psoIm2Col = nullptr, *psoPs2Add = nullptr, *psoAddIn = nullptr, *psoCropSub = nullptr, *psoTailOut = nullptr;

    // Buffers
    ID3D12Resource *wBuf = nullptr, *lrUp = nullptr, *lrBuf = nullptr;
    ID3D12Resource *bufF = nullptr, *bufT0 = nullptr, *bufA = nullptr, *bufB = nullptr, *bufC = nullptr;
    ID3D12Resource *bufV = nullptr, *bufM = nullptr;
    ID3D12Resource *outBufX4 = nullptr, *outRbX4 = nullptr;
    ID3D12Resource *outBufX2 = nullptr, *outRbX2 = nullptr;

    // Persistently mapped CPU pointers for zero-overhead per-tile I/O
    void* lrMap = nullptr;
    void* outMapX4 = nullptr;
    void* outMapX2 = nullptr;

    // Model params
    int tile = 512, margin = 32, strips = 2, usable = 448;
    int D = 0, dim = 0, nPre = 0, nBlocks = 0, nPost = 0, fineA = 0, fineB = 0;
    size_t lrBytes = 0, outBytesX4 = 0, outBytesX2 = 0;
    UINT64 totalVramBytes = 0;

    // Weight offsets
    UINT64 head_w = 0, head_b = 0;
    std::vector<DetailOffs> pre, post;
    UINT64 to_half_w = 0, to_half_b = 0;
    std::vector<BlockOffs> blocks;
    UINT64 to_full_w = 0, to_full_b = 0;
    UINT64 up0_u = 0, up0_b = 0, up3_u = 0, up3_b = 0;
    UINT64 tail_w = 0, tail_b = 0;

    // Waits for an already-signaled fence value `target` with explicit UINT64_MAX and GetDeviceRemovedReason() checks.
    int wait_for_target(UINT64 target, DWORD timeoutMs) {
        if (gpuLost || gpuHung || !dev || !fence || !ev)
            return -10;
        UINT64 done = fence->GetCompletedValue();
        if (done == UINT64_MAX) {
            gpuLost = true;
            HRESULT reason = dev->GetDeviceRemovedReason();
            return FAILED(reason) ? (int)reason : (int)DXGI_ERROR_DEVICE_REMOVED;
        }
        if (done < target) {
            HRESULT hr = fence->SetEventOnCompletion(target, ev);
            if (FAILED(hr)) {
                gpuLost = true;
                return (int)hr;
            }
            DWORD wr = WaitForSingleObject(ev, timeoutMs);
            if (wr != WAIT_OBJECT_0) {
                gpuHung = true;
                gpuLost = true;
                return -2;
            }
            done = fence->GetCompletedValue();
        }
        if (done == UINT64_MAX || done < target) {
            gpuLost = true;
            HRESULT reason = dev->GetDeviceRemovedReason();
            return FAILED(reason) ? (int)reason : (int)DXGI_ERROR_DEVICE_REMOVED;
        }
        HRESULT reason = dev->GetDeviceRemovedReason();
        if (FAILED(reason)) {
            gpuLost = true;
            return (int)reason;
        }
        return 0;
    }

    // Signals a new fence value and waits for it.
    int wait_gpu_checked(DWORD timeoutMs) {
        if (gpuLost || gpuHung || !dev || !queue || !fence || !ev)
            return -10;
        UINT64 target = ++fenceVal;
        HRESULT hr = queue->Signal(fence, target);
        if (FAILED(hr)) {
            gpuLost = true;
            return (int)hr;
        }
        return wait_for_target(target, timeoutMs);
    }

    ~WinkyD3D12Engine() {
        // Bounded drain only if the GPU is healthy; never wait INFINITE!
        if (!gpuLost && !gpuHung && queue && fence && ev)
            wait_gpu_checked(5000);
        if (gpuHung) {
            // GPU may still be reading/writing these buffers: intentionally leak handles rather than
            // blocking forever or causing a driver use-after-free; OS reclaims them at process exit.
            return;
        }
        if (lrUp && lrMap) lrUp->Unmap(0, nullptr);
        if (outRbX4 && outMapX4) outRbX4->Unmap(0, nullptr);
        if (outRbX2 && outMapX2) outRbX2->Unmap(0, nullptr);
        auto rel = [](IUnknown* p) { if (p) p->Release(); };
        for (auto* c : cmdsX2) rel(c);
        for (auto* c : cmdsX4) rel(c);
        rel(allocX2); rel(allocX4);
        rel(outRbX2); rel(outBufX2); rel(outRbX4); rel(outBufX4);
        rel(bufM); rel(bufV); rel(bufC); rel(bufB); rel(bufA); rel(bufT0); rel(bufF);
        rel(lrBuf); rel(lrUp); rel(wBuf);
        rel(psoTailOut); rel(psoCropSub); rel(psoAddIn); rel(psoPs2Add); rel(psoIm2Col);
        rel(psoWinoOutPs2); rel(psoWinoOutRes); rel(psoWinoOutRelu); rel(psoWinoIn);
        rel(psoWinoGemmSm); rel(psoGemmBias); rel(psoWinoGemm); rel(psoGemmRes);
        rel(psoGate); rel(psoDw); rel(psoHead);
        rel(fence); rel(rootSig); rel(queue); rel(dev);
        if (ev) CloseHandle(ev);
    }
};

// Records the full WinkyNet graph split into multiple short command lists (<= ~32 ms each on 1660 Ti,
// staying far below Windows' 2 s TDR timeout even on 10x slower integrated GPUs) with strict D3D12 state tracking.
static bool record_chunked_graph(
    WinkyD3D12Engine* e, ID3D12CommandAllocator* alloc, int scale,
    std::vector<ID3D12GraphicsCommandList*>& outCmds)
{
    const D3D12_GPU_VIRTUAL_ADDRESS wb = e->wBuf->GetGPUVirtualAddress();
    ID3D12Resource *curF = e->bufF, *tmpA = e->bufA, *tmpB = e->bufB, *tmpC = e->bufC;
    ID3D12Resource *bufT0 = e->bufT0, *bufV = e->bufV, *bufM = e->bufM;
    ID3D12Resource *outBuf = (scale == 4) ? e->outBufX4 : e->outBufX2;
    ID3D12Resource *outRb  = (scale == 4) ? e->outRbX4  : e->outRbX2;

    std::unordered_map<ID3D12Resource*, D3D12_RESOURCE_STATES> st;
    for (auto* r : { e->bufF, e->bufT0, e->bufA, e->bufB, e->bufC, e->bufV, e->bufM, outBuf })
        st[r] = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    st[e->lrBuf] = D3D12_RESOURCE_STATE_COPY_DEST;

    ID3D12GraphicsCommandList* cmd = nullptr;
    auto openChunk = [&]() -> bool {
        if (FAILED(e->dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, alloc, nullptr, IID_PPV_ARGS(&cmd))))
            return false;
        cmd->SetComputeRootSignature(e->rootSig);
        return true;
    };
    auto closeChunk = [&]() -> bool {
        if (!cmd) return true;
        if (FAILED(cmd->Close())) { cmd->Release(); cmd = nullptr; return false; }
        outCmds.push_back(cmd);
        cmd = nullptr;
        return true;
    };
    auto splitChunk = [&]() -> bool {
        return closeChunk() && openChunk();
    };

    if (!openChunk()) return false;

    auto ensure = [&](ID3D12Resource* res, D3D12_RESOURCE_STATES target) {
        auto it = st.find(res);
        if (it == st.end()) return;
        if (it->second == target) {
            if (target == D3D12_RESOURCE_STATE_UNORDERED_ACCESS) {
                D3D12_RESOURCE_BARRIER b{};
                b.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
                b.UAV.pResource = res;
                cmd->ResourceBarrier(1, &b);
            }
            return;
        }
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = res;
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = it->second;
        b.Transition.StateAfter  = target;
        cmd->ResourceBarrier(1, &b);
        it->second = target;
    };
    const auto SRV = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    const auto UAV = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;

    auto run_wino = [&](ID3D12Resource* src, UINT64 uOff, UINT64 bOff, ID3D12Resource* resOpt,
                        ID3D12Resource* dst, int H, int W, int Ci, int Co, int outMode) {
        UINT nTiles = UINT((H / 2) * (W / 2));
        ensure(src, SRV); ensure(bufV, UAV);
        {
            UINT pc[4] = { (UINT)H, (UINT)W, (UINT)Ci, 0 };
            cmd->SetPipelineState(e->psoWinoIn);
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, src->GetGPUVirtualAddress());
            cmd->SetComputeRootUnorderedAccessView(6, bufV->GetGPUVirtualAddress());
            cmd->Dispatch(((W / 2) + 3) / 4, ((H / 2) + 3) / 4, (Ci + 63) / 64);
        }
        ensure(bufV, SRV); ensure(bufM, UAV);
        {
            UINT pc[4] = { nTiles, (UINT)Co, (UINT)Ci, 0 };
            if ((Co % 64 == 0) && (Ci % 32 == 0)) {
                cmd->SetPipelineState(e->psoWinoGemm);
                cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
                cmd->SetComputeRootShaderResourceView(1, bufV->GetGPUVirtualAddress());
                cmd->SetComputeRootShaderResourceView(2, wb + uOff);
                cmd->SetComputeRootUnorderedAccessView(6, bufM->GetGPUVirtualAddress());
                cmd->Dispatch(Co / 64, (nTiles + 127) / 128, 16);
            } else {
                cmd->SetPipelineState(e->psoWinoGemmSm);
                cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
                cmd->SetComputeRootShaderResourceView(1, bufV->GetGPUVirtualAddress());
                cmd->SetComputeRootShaderResourceView(2, wb + uOff);
                cmd->SetComputeRootUnorderedAccessView(6, bufM->GetGPUVirtualAddress());
                cmd->Dispatch(Co / 32, (nTiles + 63) / 64, 16);
            }
        }
        ensure(bufM, SRV); if (outMode == 1) ensure(resOpt, SRV); ensure(dst, UAV);
        {
            UINT pc[4] = { (UINT)H, (UINT)W, (UINT)Co, 0 };
            cmd->SetPipelineState(outMode == 0 ? e->psoWinoOutRelu : (outMode == 1 ? e->psoWinoOutRes : e->psoWinoOutPs2));
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, bufM->GetGPUVirtualAddress());
            cmd->SetComputeRootShaderResourceView(2, wb + bOff);
            if (outMode == 1) cmd->SetComputeRootShaderResourceView(3, resOpt->GetGPUVirtualAddress());
            cmd->SetComputeRootUnorderedAccessView(6, dst->GetGPUVirtualAddress());
            cmd->Dispatch((nTiles + 7) / 8, (Co + 63) / 64, 1);
        }
    };

    // --- Chunk 0: Upload lr + head + pre + to_half ---
    ensure(e->lrBuf, D3D12_RESOURCE_STATE_COPY_DEST);
    cmd->CopyResource(e->lrBuf, e->lrUp);
    ensure(e->lrBuf, SRV);

    ensure(curF, UAV);
    {
        UINT pc[4] = { (UINT)e->tile, (UINT)e->tile, (UINT)e->D, 0 };
        cmd->SetPipelineState(e->psoHead);
        cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, e->lrBuf->GetGPUVirtualAddress());
        cmd->SetComputeRootShaderResourceView(2, wb + e->head_w);
        cmd->SetComputeRootShaderResourceView(3, wb + e->head_b);
        cmd->SetComputeRootUnorderedAccessView(6, curF->GetGPUVirtualAddress());
        cmd->Dispatch(e->tile / 8, e->tile / 8, e->D / 32);
    }

    for (int i = 0; i < e->nPre; i++) {
        run_wino(curF, e->pre[i].a_u, e->pre[i].a_b, nullptr, tmpA, e->tile, e->tile, e->D, e->D, 0);
        run_wino(tmpA, e->pre[i].b_u, e->pre[i].b_b, curF,    tmpB, e->tile, e->tile, e->D, e->D, 1);
        std::swap(curF, tmpB);
    }

    const int Hh = e->tile / 2, Wh = e->tile / 2;
    const UINT Mh = UINT(Hh * Wh);
    ensure(curF, SRV); ensure(tmpA, UAV);
    {
        UINT pc[8] = { (UINT)e->tile, (UINT)e->tile, (UINT)e->D, 0, 0, 0, 0, 0 };
        cmd->SetPipelineState(e->psoIm2Col);
        cmd->SetComputeRoot32BitConstants(0, 8, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, curF->GetGPUVirtualAddress());
        cmd->SetComputeRootUnorderedAccessView(6, tmpA->GetGPUVirtualAddress());
        UINT total = Mh * UINT(e->D / 4);
        cmd->Dispatch((total + 255) / 256, 1, 1);
    }
    ensure(tmpA, SRV); ensure(bufT0, UAV);
    {
        UINT pc[4] = { Mh, (UINT)e->dim, (UINT)(e->D * 4), 0 };
        cmd->SetPipelineState(e->psoGemmBias);
        cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, tmpA->GetGPUVirtualAddress());
        cmd->SetComputeRootShaderResourceView(2, wb + e->to_half_w);
        cmd->SetComputeRootShaderResourceView(3, wb + e->to_half_b);
        cmd->SetComputeRootUnorderedAccessView(6, bufT0->GetGPUVirtualAddress());
        cmd->Dispatch(e->dim / 64, (Mh + 127) / 128, 1);
    }
    if (!splitChunk()) return false;

    // --- Trunk chunks: split into short groups of 4-5 blocks (<= ~37 ms each on 1660 Ti -> <= ~370 ms on 10x slower iGPU) ---
    ID3D12Resource* curX = bufT0;
    const int BlocksPerChunk = (e->nBlocks >= 16) ? 5 : 4;
    for (int b = 0; b < e->nBlocks; b++) {
        const auto& o = e->blocks[b];
        ID3D12Resource *dBuf, *gBuf, *x1Buf, *hBuf, *nextX;
        if (curX == bufT0) {
            dBuf = tmpA; gBuf = tmpB; x1Buf = tmpC; hBuf = tmpA; nextX = tmpB;
        } else if (curX == tmpB) {
            dBuf = tmpA; gBuf = tmpC; x1Buf = tmpA; hBuf = tmpB; nextX = tmpC;
        } else {
            dBuf = tmpA; gBuf = tmpB; x1Buf = tmpA; hBuf = tmpC; nextX = tmpB;
        }
        ensure(curX, SRV); ensure(dBuf, UAV);
        {
            UINT pc[4] = { (UINT)Hh, (UINT)Wh, (UINT)e->dim, 0 };
            cmd->SetPipelineState(e->psoDw);
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, curX->GetGPUVirtualAddress());
            cmd->SetComputeRootShaderResourceView(2, wb + o.dw_w);
            cmd->SetComputeRootShaderResourceView(3, wb + o.dw_b);
            cmd->SetComputeRootUnorderedAccessView(6, dBuf->GetGPUVirtualAddress());
            cmd->Dispatch(Wh / 8, Hh / 8, e->dim / 32);
        }
        ensure(dBuf, SRV); ensure(gBuf, UAV);
        {
            UINT pc[4] = { Mh, (UINT)e->dim, (UINT)e->dim, 0 };
            cmd->SetPipelineState(e->psoGate);
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, dBuf->GetGPUVirtualAddress());
            cmd->SetComputeRootShaderResourceView(2, wb + o.val_w);
            cmd->SetComputeRootShaderResourceView(3, wb + o.val_b);
            cmd->SetComputeRootShaderResourceView(4, wb + o.gate_w);
            cmd->SetComputeRootShaderResourceView(5, wb + o.gate_b);
            cmd->SetComputeRootUnorderedAccessView(6, gBuf->GetGPUVirtualAddress());
            cmd->Dispatch(e->dim / 64, Mh / 64, 1);
        }
        ensure(gBuf, SRV); ensure(curX, SRV); ensure(x1Buf, UAV);
        {
            UINT pc[4] = { Mh, (UINT)e->dim, (UINT)e->dim, 0 };
            cmd->SetPipelineState(e->psoGemmRes);
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, gBuf->GetGPUVirtualAddress());
            cmd->SetComputeRootShaderResourceView(2, wb + o.down_w);
            cmd->SetComputeRootShaderResourceView(3, wb + o.down_b);
            cmd->SetComputeRootShaderResourceView(4, curX->GetGPUVirtualAddress());
            cmd->SetComputeRootUnorderedAccessView(6, x1Buf->GetGPUVirtualAddress());
            cmd->Dispatch(e->dim / 64, Mh / 128, 1);
        }
        run_wino(x1Buf, o.loc_u, o.loc_b, nullptr, hBuf, Hh, Wh, e->dim, e->dim, 0);
        ensure(hBuf, SRV); ensure(x1Buf, SRV); ensure(nextX, UAV);
        {
            UINT pc[4] = { Mh, (UINT)e->dim, (UINT)e->dim, 0 };
            cmd->SetPipelineState(e->psoGemmRes);
            cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
            cmd->SetComputeRootShaderResourceView(1, hBuf->GetGPUVirtualAddress());
            cmd->SetComputeRootShaderResourceView(2, wb + o.mix_w);
            cmd->SetComputeRootShaderResourceView(3, wb + o.mix_b);
            cmd->SetComputeRootShaderResourceView(4, x1Buf->GetGPUVirtualAddress());
            cmd->SetComputeRootUnorderedAccessView(6, nextX->GetGPUVirtualAddress());
            cmd->Dispatch(e->dim / 64, Mh / 128, 1);
        }
        curX = nextX;
        if ((b + 1) % BlocksPerChunk == 0 || b == e->nBlocks - 1) {
            if (!splitChunk()) return false;
        }
    }

    // --- Post chunk: trunk skip + to_full + post ---
    ensure(curX, SRV); ensure(bufT0, SRV); ensure(tmpA, UAV);
    {
        UINT cnt4 = Mh * UINT(e->dim / 4);
        UINT pc[8] = { cnt4, 0, 0, 0, 0, 0, 0, 0 };
        cmd->SetPipelineState(e->psoAddIn);
        cmd->SetComputeRoot32BitConstants(0, 8, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, curX->GetGPUVirtualAddress());
        cmd->SetComputeRootShaderResourceView(2, bufT0->GetGPUVirtualAddress());
        cmd->SetComputeRootUnorderedAccessView(6, tmpA->GetGPUVirtualAddress());
        cmd->Dispatch((cnt4 + 255) / 256, 1, 1);
    }

    ensure(tmpA, SRV); ensure(tmpB, UAV);
    {
        UINT pc[4] = { Mh, (UINT)(e->D * 4), (UINT)e->dim, 0 };
        cmd->SetPipelineState(e->psoGemmBias);
        cmd->SetComputeRoot32BitConstants(0, 4, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, tmpA->GetGPUVirtualAddress());
        cmd->SetComputeRootShaderResourceView(2, wb + e->to_full_w);
        cmd->SetComputeRootShaderResourceView(3, wb + e->to_full_b);
        cmd->SetComputeRootUnorderedAccessView(6, tmpB->GetGPUVirtualAddress());
        cmd->Dispatch((e->D * 4) / 64, Mh / 128, 1);
    }
    ensure(tmpB, SRV); ensure(curF, UAV);
    {
        UINT pc[8] = { (UINT)e->tile, (UINT)e->tile, (UINT)e->D, 0, 0, 0, 0, 0 };
        cmd->SetPipelineState(e->psoPs2Add);
        cmd->SetComputeRoot32BitConstants(0, 8, pc, 0);
        cmd->SetComputeRootShaderResourceView(1, tmpB->GetGPUVirtualAddress());
        cmd->SetComputeRootUnorderedAccessView(6, curF->GetGPUVirtualAddress());
        UINT total = Mh * UINT(e->D / 4);
        cmd->Dispatch((total + 255) / 256, 1, 1);
    }

    for (int i = 0; i < e->nPost; i++) {
        run_wino(curF, e->post[i].a_u, e->post[i].a_b, nullptr, tmpA, e->tile, e->tile, e->D, e->D, 0);
        run_wino(tmpA, e->post[i].b_u, e->post[i].b_b, curF,    tmpB, e->tile, e->tile, e->D, e->D, 1);
        std::swap(curF, tmpB);
    }
    if (!splitChunk()) return false;

    // --- Fine tail chunks: EarlyCrop strips/quadrants (split between top & bottom rows on 4-quadrant Detailed) ---
    const int nRows = (e->strips >= 2) ? 2 : 1;
    const int nCols = (e->strips == 4) ? 2 : 1;
    const int uH = e->usable / nRows;
    const int uW = e->usable / nCols;
    const int fullOutH = e->usable * scale;
    const int fullOutW = e->usable * scale;

    ensure(curF, SRV);
    for (int ry = 0; ry < nRows; ry++) {
        for (int rx = 0; rx < nCols; rx++) {
            int subH = uH + 8;
            int subW = uW + 8;
            int srcY0 = e->margin - 4 + ry * uH;
            int srcX0 = e->margin - 4 + rx * uW;

            ensure(tmpA, UAV);
            {
                UINT pc[8] = { (UINT)e->tile, (UINT)subH, (UINT)subW, (UINT)e->D, (UINT)srcY0, (UINT)srcX0, 0, 0 };
                cmd->SetPipelineState(e->psoCropSub);
                cmd->SetComputeRoot32BitConstants(0, 8, pc, 0);
                cmd->SetComputeRootShaderResourceView(1, curF->GetGPUVirtualAddress());
                cmd->SetComputeRootUnorderedAccessView(6, tmpA->GetGPUVirtualAddress());
                UINT total = UINT(subH * subW * (e->D / 4));
                cmd->Dispatch((total + 255) / 256, 1, 1);
            }
            run_wino(tmpA, e->up0_u, e->up0_b, nullptr, tmpB, subH, subW, e->D, e->fineA * 4, 2);
            run_wino(tmpB, e->up3_u, e->up3_b, nullptr, tmpA, subH * 2, subW * 2, e->fineA, e->fineB * 4, 2);

            ensure(tmpA, SRV); ensure(outBuf, UAV);
            {
                int subOutH = uH * scale;
                int subOutW = uW * scale;
                int dstY0 = ry * uH * scale;
                int dstX0 = rx * uW * scale;
                UINT pc[12] = {
                    (UINT)(subW * 4), (UINT)e->fineB, (UINT)e->tile, (UINT)e->tile,
                    (UINT)e->margin, (UINT)dstY0, (UINT)dstX0, (UINT)fullOutW,
                    (UINT)subOutH, (UINT)subOutW, (UINT)fullOutH, (UINT)scale
                };
                cmd->SetPipelineState(e->psoTailOut);
                cmd->SetComputeRoot32BitConstants(0, 12, pc, 0);
                cmd->SetComputeRootShaderResourceView(1, tmpA->GetGPUVirtualAddress());
                cmd->SetComputeRootShaderResourceView(2, wb + e->tail_w);
                cmd->SetComputeRootShaderResourceView(3, wb + e->tail_b);
                cmd->SetComputeRootShaderResourceView(4, e->lrBuf->GetGPUVirtualAddress());
                cmd->SetComputeRootUnorderedAccessView(6, outBuf->GetGPUVirtualAddress());
                cmd->Dispatch(((subOutW / 4) + 7) / 8, (subOutH + 7) / 8, 1);
            }
        }
        if (e->strips == 4 && ry == 0) {
            if (!splitChunk()) return false;
        }
    }

    // Copy outBuf -> readback, and restore ALL buffers to their initial states for clean re-execution!
    ensure(outBuf, D3D12_RESOURCE_STATE_COPY_SOURCE);
    cmd->CopyResource(outRb, outBuf);
    ensure(outBuf, UAV);
    ensure(e->lrBuf, D3D12_RESOURCE_STATE_COPY_DEST);
    for (auto* r : { e->bufF, e->bufT0, e->bufA, e->bufB, e->bufC, e->bufV, e->bufM })
        ensure(r, UAV);

    return closeChunk();
}

// Tests only (-DWINKY_TRACE): time spent in each step of WinkyD3D12_Create.
#ifdef WINKY_TRACE
#include <cstdio>
static void winky_mark(const char* what) {
    static LARGE_INTEGER last, freq; LARGE_INTEGER now;
    QueryPerformanceFrequency(&freq); QueryPerformanceCounter(&now);
    if (what) { printf("    %-16s %6.0f ms\n", what, 1000.0 * (now.QuadPart - last.QuadPart) / freq.QuadPart); fflush(stdout); }
    QueryPerformanceCounter(&last);
}
#define WINKY_MARK(x) winky_mark(x)
#else
#define WINKY_MARK(x) ((void)0)
#endif

struct PsoJob { const unsigned char* code; size_t size; ID3D12PipelineState** dst; };

// Compiles pipelines on a few threads (ID3D12Device is free-threaded). join() waits and says whether all succeeded.
class PsoBuilder {
public:
    PsoBuilder(ID3D12Device* device, ID3D12RootSignature* sig, std::vector<PsoJob> list)
        : dev(device), root(sig), jobs(std::move(list)) {
        SYSTEM_INFO si{}; GetSystemInfo(&si);
        int count = std::min<int>({ (int)jobs.size(), std::max<int>(1, (int)si.dwNumberOfProcessors - 1), 8 });
        for (int i = 0; i < count; i++)
            if (HANDLE h = CreateThread(nullptr, 0, entry, this, 0, nullptr)) threads.push_back(h);
    }
    ~PsoBuilder() { join(); }
    bool join() {
        work(); // also covers the case where no thread could start
        for (HANDLE h : threads) { WaitForSingleObject(h, INFINITE); CloseHandle(h); }
        threads.clear();
        return failed == 0;
    }
private:
    static DWORD WINAPI entry(void* self) { ((PsoBuilder*)self)->work(); return 0; }
    void work() {
        for (LONG i; (i = InterlockedIncrement(&next) - 1) < (LONG)jobs.size();) {
            D3D12_COMPUTE_PIPELINE_STATE_DESC pd{};
            pd.pRootSignature = root;
            pd.CS = { jobs[i].code, jobs[i].size };
#ifdef WINKY_TRACE
            LARGE_INTEGER t0, t1, tf; QueryPerformanceFrequency(&tf); QueryPerformanceCounter(&t0);
#endif
            if (FAILED(dev->CreateComputePipelineState(&pd, IID_PPV_ARGS(jobs[i].dst)))) InterlockedIncrement(&failed);
#ifdef WINKY_TRACE
            QueryPerformanceCounter(&t1);
            printf("      pso %2d: %6.0f ms (%u bytes)\n", (int)i, 1000.0 * (t1.QuadPart - t0.QuadPart) / tf.QuadPart, (unsigned)jobs[i].size);
#endif
        }
    }
    ID3D12Device* dev; ID3D12RootSignature* root; std::vector<PsoJob> jobs; std::vector<HANDLE> threads;
    volatile LONG next = 0, failed = 0;
};

extern "C" {

__declspec(dllexport) int WinkyD3D12_IsSupported(void) {
    ID3D12Device* dev = nullptr;
    std::string err;
    if (!create_high_perf_device(&dev, err)) return 0;
    dev->Release();
    return 1;
}

__declspec(dllexport) void* WinkyD3D12_Create(
    const wchar_t* onnxPath, int tileSize, int margin, int strips, char* errBuf, int errBufLen)
{
    std::string err;
    WINKY_MARK(nullptr);
    if (!onnxPath || tileSize <= 0 || (tileSize % 16) != 0 || margin < 4 || (strips != 1 && strips != 2 && strips != 4)) {
        set_err(errBuf, errBufLen, "Invalid arguments");
        return nullptr;
    }

    std::unordered_map<std::string, Tensor> inits;
    if (!onnx_reader::load_initializers(onnxPath, inits, err)) {
        set_err(errBuf, errBufLen, err);
        return nullptr;
    }

    WINKY_MARK("file read");
    auto findT = [&](const std::string& base) -> const Tensor* {
        auto it = inits.find(base);
        if (it != inits.end()) return &it->second;
        it = inits.find(base + "_fp16");
        if (it != inits.end()) return &it->second;
        return nullptr;
    };
    auto reqT = [&](const std::string& base) -> const Tensor* {
        const Tensor* t = findT(base);
        if (!t) err = "Missing ONNX tensor: " + base;
        return t;
    };

    auto* e = new WinkyD3D12Engine();
    e->tile = tileSize;
    e->margin = margin;
    e->strips = strips;
    e->usable = tileSize - 2 * margin;
    if (e->usable <= 0 || (e->usable % 4) != 0) {
        delete e; set_err(errBuf, errBufLen, "Invalid usable tile size"); return nullptr;
    }

    const Tensor* tHeadW = reqT("net.head.weight");
    const Tensor* tHeadB = reqT("net.head.bias");
    const Tensor* tToHalfW = reqT("net.to_half.weight");
    const Tensor* tToHalfB = reqT("net.to_half.bias");
    const Tensor* tToFullW = reqT("net.to_full.0.weight");
    const Tensor* tToFullB = reqT("net.to_full.0.bias");
    const Tensor* tUp0W = reqT("net.up.0.weight");
    const Tensor* tUp0B = reqT("net.up.0.bias");
    const Tensor* tUp3W = reqT("net.up.3.weight");
    const Tensor* tUp3B = reqT("net.up.3.bias");
    const Tensor* tTailW = reqT("net.tail.weight");
    const Tensor* tTailB = reqT("net.tail.bias");
    if (!err.empty()) { delete e; set_err(errBuf, errBufLen, err); return nullptr; }

    e->D = (int)tHeadW->dims[0];
    e->dim = (int)tToHalfW->dims[0];
    e->fineA = (int)tUp0W->dims[0] / 4;
    e->fineB = (int)tUp3W->dims[0] / 4;
    while (findT("net.pre." + std::to_string(e->nPre) + ".a.fused.weight")) e->nPre++;
    while (findT("net.trunk." + std::to_string(e->nBlocks) + ".dw.weight")) e->nBlocks++;
    while (findT("net.post." + std::to_string(e->nPost) + ".a.fused.weight")) e->nPost++;

    if (e->nBlocks <= 0 || (e->D % 32) != 0 || (e->dim % 64) != 0 || (e->fineB % 4) != 0) {
        delete e; set_err(errBuf, errBufLen, "Unsupported WinkyNet channel configuration"); return nullptr;
    }

    if (!create_high_perf_device(&e->dev, err)) {
        delete e; set_err(errBuf, errBufLen, err); return nullptr;
    }

    WINKY_MARK("device");
    D3D12_COMMAND_QUEUE_DESC qd{}; qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
    if (FAILED(e->dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&e->queue))) ||
        FAILED(e->dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&e->fence))) ||
        FAILED(e->dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&e->allocX4))) ||
        FAILED(e->dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&e->allocX2)))) {
        delete e; set_err(errBuf, errBufLen, "D3D12 queue/fence/allocator creation failed"); return nullptr;
    }
    e->ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);

    D3D12_ROOT_PARAMETER rp[7]{};
    rp[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
    rp[0].Constants.ShaderRegister = 0; rp[0].Constants.Num32BitValues = 12;
    for (UINT i = 0; i < 5; i++) {
        rp[1 + i].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        rp[1 + i].Descriptor.ShaderRegister = i;
    }
    rp[6].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
    rp[6].Descriptor.ShaderRegister = 0;
#ifdef WINKY_COLD
    rp[0].Constants.Num32BitValues = 12 + (GetTickCount() / 50) % 40; // tests only: defeats the driver's shader cache
#endif
    D3D12_ROOT_SIGNATURE_DESC rsd{ 7, rp, 0, nullptr, D3D12_ROOT_SIGNATURE_FLAG_NONE };
    ID3DBlob *sigBlob = nullptr, *errBlob = nullptr;
    HRESULT hr = D3D12SerializeRootSignature(&rsd, D3D_ROOT_SIGNATURE_VERSION_1, &sigBlob, &errBlob);
    if (errBlob) errBlob->Release();
    if (FAILED(hr) || FAILED(e->dev->CreateRootSignature(0, sigBlob->GetBufferPointer(), sigBlob->GetBufferSize(), IID_PPV_ARGS(&e->rootSig)))) {
        if (sigBlob) sigBlob->Release();
        delete e; set_err(errBuf, errBufLen, "Root signature creation failed"); return nullptr;
    }
    sigBlob->Release();

    // The driver compiles the shaders on the first run on a PC (slow, above all on integrated graphics): all of them at
    // the same time, on several threads, while this thread prepares the weights.
    PsoBuilder psos(e->dev, e->rootSig, {
        { kDxil_head_conv3x3,  kDxil_head_conv3x3_Size,  &e->psoHead },
        { kDxil_dw7x7,         kDxil_dw7x7_Size,         &e->psoDw },
        { kDxil_gatemul,       kDxil_gatemul_Size,       &e->psoGate },
        { kDxil_gemm_res,      kDxil_gemm_res_Size,      &e->psoGemmRes },
        { kDxil_wino_gemm,     kDxil_wino_gemm_Size,     &e->psoWinoGemm },
        { kDxil_gemm_bias,     kDxil_gemm_bias_Size,     &e->psoGemmBias },
        { kDxil_wino_gemm_sm,  kDxil_wino_gemm_sm_Size,  &e->psoWinoGemmSm },
        { kDxil_wino_in,       kDxil_wino_in_Size,       &e->psoWinoIn },
        { kDxil_wino_out_relu, kDxil_wino_out_relu_Size, &e->psoWinoOutRelu },
        { kDxil_wino_out_res,  kDxil_wino_out_res_Size,  &e->psoWinoOutRes },
        { kDxil_wino_out_ps2,  kDxil_wino_out_ps2_Size,  &e->psoWinoOutPs2 },
        { kDxil_im2col2x2,     kDxil_im2col2x2_Size,     &e->psoIm2Col },
        { kDxil_ps2_add,       kDxil_ps2_add_Size,       &e->psoPs2Add },
        { kDxil_add_inplace,   kDxil_add_inplace_Size,   &e->psoAddIn },
        { kDxil_crop_sub,      kDxil_crop_sub_Size,      &e->psoCropSub },
        { kDxil_tail_out,      kDxil_tail_out_Size,      &e->psoTailOut } });
    WINKY_MARK("psos started");

    std::vector<uint8_t> wBlob;
    auto pushF16 = [&](const float* src, size_t n) -> UINT64 {
        while (wBlob.size() % 256) wBlob.push_back(0);
        UINT64 off = wBlob.size();
        wBlob.resize(off + n * 2);
        uint16_t* dst = (uint16_t*)(wBlob.data() + off);
        for (size_t i = 0; i < n; i++) dst[i] = f32_to_f16(src[i]);
        return off;
    };
    auto pushF32 = [&](const float* src, size_t n) -> UINT64 {
        while (wBlob.size() % 256) wBlob.push_back(0);
        UINT64 off = wBlob.size();
        wBlob.resize(off + n * 4);
        memcpy(wBlob.data() + off, src, n * 4);
        return off;
    };

    {
        std::vector<float> hw(27 * e->D);
        for (int co = 0; co < e->D; co++)
            for (int ic = 0; ic < 3; ic++)
                for (int ky = 0; ky < 3; ky++)
                    for (int kx = 0; kx < 3; kx++)
                        hw[((ky * 3 + kx) * 3 + ic) * e->D + co] = tHeadW->data[((co * 3 + ic) * 3 + ky) * 3 + kx];
        e->head_w = pushF16(hw.data(), hw.size());
        e->head_b = pushF16(tHeadB->data.data(), e->D);
    }

    std::vector<float> tmpU;
    auto packDetail = [&](const std::string& prefix, int count, std::vector<DetailOffs>& list) -> bool {
        list.resize(count);
        for (int i = 0; i < count; i++) {
            std::string p = prefix + "." + std::to_string(i);
            const Tensor *aw = reqT(p + ".a.fused.weight"), *ab = reqT(p + ".a.fused.bias");
            const Tensor *bw = reqT(p + ".b.fused.weight"), *bb = reqT(p + ".b.fused.bias");
            if (!err.empty()) return false;
            winograd_transform(aw->data.data(), e->D, e->D, tmpU);
            list[i].a_u = pushF16(tmpU.data(), tmpU.size());
            list[i].a_b = pushF16(ab->data.data(), e->D);
            winograd_transform(bw->data.data(), e->D, e->D, tmpU);
            list[i].b_u = pushF16(tmpU.data(), tmpU.size());
            list[i].b_b = pushF16(bb->data.data(), e->D);
        }
        return true;
    };
    if (!packDetail("net.pre", e->nPre, e->pre) || !packDetail("net.post", e->nPost, e->post)) {
        psos.join(); delete e; set_err(errBuf, errBufLen, err); return nullptr;
    }

    {
        std::vector<float> w(size_t(4 * e->D) * e->dim);
        for (int co = 0; co < e->dim; co++)
            for (int ci = 0; ci < e->D; ci++)
                for (int ky = 0; ky < 2; ky++)
                    for (int kx = 0; kx < 2; kx++)
                        w[((ky * 2 + kx) * e->D + ci) * e->dim + co] = tToHalfW->data[((co * e->D + ci) * 2 + ky) * 2 + kx];
        e->to_half_w = pushF16(w.data(), w.size());
        e->to_half_b = pushF16(tToHalfB->data.data(), e->dim);
    }

    e->blocks.resize(e->nBlocks);
    std::vector<float> tmpT(size_t(e->dim) * e->dim);
    auto push1x1T = [&](const Tensor* wt) -> UINT64 {
        for (int co = 0; co < e->dim; co++)
            for (int ci = 0; ci < e->dim; ci++)
                tmpT[ci * e->dim + co] = wt->data[co * e->dim + ci];
        return pushF16(tmpT.data(), tmpT.size());
    };
    for (int i = 0; i < e->nBlocks; i++) {
        std::string p = "net.trunk." + std::to_string(i);
        const Tensor *dww = reqT(p + ".dw.weight"), *dwb = reqT(p + ".dw.bias");
        const Tensor *vw  = reqT(p + ".value.weight"), *vb = reqT(p + ".value.bias");
        const Tensor *gw  = reqT(p + ".gate.weight"),  *gb = reqT(p + ".gate.bias");
        const Tensor *dnw = reqT(p + ".down.weight"),  *dnb = reqT(p + ".down.bias");
        const Tensor *lw  = reqT(p + ".local.fused.weight"), *lb = reqT(p + ".local.fused.bias");
        const Tensor *mw  = reqT(p + ".mix.weight"),   *mb = reqT(p + ".mix.bias");
        if (!err.empty()) { psos.join(); delete e; set_err(errBuf, errBufLen, err); return nullptr; }

        std::vector<float> dw(49 * e->dim);
        for (int c = 0; c < e->dim; c++)
            for (int k = 0; k < 49; k++)
                dw[k * e->dim + c] = dww->data[c * 49 + k];
        e->blocks[i].dw_w   = pushF16(dw.data(), dw.size());
        e->blocks[i].dw_b   = pushF16(dwb->data.data(), e->dim);
        e->blocks[i].val_w  = push1x1T(vw);
        e->blocks[i].val_b  = pushF16(vb->data.data(), e->dim);
        e->blocks[i].gate_w = push1x1T(gw);
        e->blocks[i].gate_b = pushF16(gb->data.data(), e->dim);
        e->blocks[i].down_w = push1x1T(dnw);
        e->blocks[i].down_b = pushF16(dnb->data.data(), e->dim);
        winograd_transform(lw->data.data(), e->dim, e->dim, tmpU);
        e->blocks[i].loc_u  = pushF16(tmpU.data(), tmpU.size());
        e->blocks[i].loc_b  = pushF16(lb->data.data(), e->dim);
        e->blocks[i].mix_w  = push1x1T(mw);
        e->blocks[i].mix_b  = pushF16(mb->data.data(), e->dim);
    }

    {
        int C4D = 4 * e->D;
        std::vector<float> w(size_t(e->dim) * C4D), b(C4D);
        for (int co = 0; co < e->D; co++) {
            for (int sub = 0; sub < 4; sub++) {
                int chPt = co * 4 + sub;
                int chOurs = sub * e->D + co;
                b[chOurs] = tToFullB->data[chPt];
                for (int ci = 0; ci < e->dim; ci++)
                    w[ci * C4D + chOurs] = tToFullW->data[chPt * e->dim + ci];
            }
        }
        e->to_full_w = pushF16(w.data(), w.size());
        e->to_full_b = pushF16(b.data(), b.size());
    }

    auto packUp = [&](const Tensor* wt, const Tensor* bt, int Ci, int Cout, UINT64& outUOff, UINT64& outBOff) {
        int C4 = Cout * 4;
        std::vector<float> wRe(size_t(C4) * Ci * 9), bRe(C4);
        for (int co = 0; co < Cout; co++) {
            for (int sub = 0; sub < 4; sub++) {
                int chPt = co * 4 + sub;
                int chOurs = sub * Cout + co;
                bRe[chOurs] = bt->data[chPt];
                memcpy(wRe.data() + size_t(chOurs) * Ci * 9, wt->data.data() + size_t(chPt) * Ci * 9, size_t(Ci) * 9 * sizeof(float));
            }
        }
        winograd_transform(wRe.data(), Ci, C4, tmpU);
        outUOff = pushF16(tmpU.data(), tmpU.size());
        outBOff = pushF16(bRe.data(), bRe.size());
    };
    packUp(tUp0W, tUp0B, e->D,     e->fineA, e->up0_u, e->up0_b);
    packUp(tUp3W, tUp3B, e->fineA, e->fineB, e->up3_u, e->up3_b);

    {
        std::vector<float> tw(3 * 9 * e->fineB);
        for (int co = 0; co < 3; co++)
            for (int ci = 0; ci < e->fineB; ci++)
                for (int k = 0; k < 9; k++)
                    tw[(co * 9 + k) * e->fineB + ci] = tTailW->data[(co * e->fineB + ci) * 9 + k];
        e->tail_w = pushF32(tw.data(), tw.size());
        e->tail_b = pushF32(tTailB->data.data(), 3);
    }

    WINKY_MARK("weights packed");
    if (!psos.join()) {
        delete e; set_err(errBuf, errBufLen, "CreateComputePipelineState failed for SM 6.2 shader"); return nullptr;
    }
    WINKY_MARK("psos ready");

    const size_t fullAct = size_t(e->tile) * e->tile * e->D * 2;
    const size_t halfAct = size_t(e->tile / 2) * (e->tile / 2) * e->dim * 2;
    const size_t toFullTmp = size_t(e->tile / 2) * (e->tile / 2) * (4 * e->D) * 2;
    const int nRows = (e->strips >= 2) ? 2 : 1;
    const int nCols = (e->strips == 4) ? 2 : 1;
    const int subH = e->usable / nRows + 8;
    const int subW = e->usable / nCols + 8;
    const size_t up0Out = size_t(subH * 2) * (subW * 2) * e->fineA * 2;
    const size_t up3Out = size_t(subH * 4) * (subW * 4) * e->fineB * 2;
    const size_t poolSz = std::max({ fullAct, halfAct, toFullTmp, up0Out, up3Out });

    const size_t winoDetail = size_t(16) * (e->tile / 2) * (e->tile / 2) * e->D * 2;
    const size_t winoTrunk  = size_t(16) * (e->tile / 4) * (e->tile / 4) * e->dim * 2;
    const size_t winoUp0M   = size_t(16) * (subH / 2) * (subW / 2) * (e->fineA * 4) * 2;
    const size_t winoUp3M   = size_t(16) * subH * subW * (e->fineB * 4) * 2;
    const size_t winoSz = std::max({ winoDetail, winoTrunk, winoUp0M, winoUp3M });

    e->lrBytes = size_t(3) * e->tile * e->tile * 4;
    e->outBytesX4 = size_t(3) * (e->usable * 4) * (e->usable * 4);
    e->outBytesX2 = size_t(3) * (e->usable * 2) * (e->usable * 2);

    ID3D12Resource* wUp = create_buf(e->dev, wBlob.size(), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
    e->wBuf     = create_buf(e->dev, wBlob.size(), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
    e->lrUp     = create_buf(e->dev, e->lrBytes,   D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ);
    e->lrBuf    = create_buf(e->dev, e->lrBytes,   D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
    e->bufF     = create_buf(e->dev, poolSz,       D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufT0    = create_buf(e->dev, halfAct,      D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufA     = create_buf(e->dev, poolSz,       D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufB     = create_buf(e->dev, poolSz,       D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufC     = create_buf(e->dev, halfAct,      D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufV     = create_buf(e->dev, winoSz,       D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->bufM     = create_buf(e->dev, winoSz,       D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->outBufX4 = create_buf(e->dev, e->outBytesX4, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->outRbX4  = create_buf(e->dev, e->outBytesX4, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
    e->outBufX2 = create_buf(e->dev, e->outBytesX2, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    e->outRbX2  = create_buf(e->dev, e->outBytesX2, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);

    if (!wUp || !e->wBuf || !e->lrUp || !e->lrBuf || !e->bufF || !e->bufT0 || !e->bufA || !e->bufB || !e->bufC ||
        !e->bufV || !e->bufM || !e->outBufX4 || !e->outRbX4 || !e->outBufX2 || !e->outRbX2) {
        if (wUp) wUp->Release();
        delete e; set_err(errBuf, errBufLen, "D3D12 VRAM allocation failed"); return nullptr;
    }

    e->totalVramBytes = wBlob.size() + e->lrBytes + poolSz * 3 + halfAct * 2 + winoSz * 2 + e->outBytesX4 + e->outBytesX2;

    // Upload weights once, wait with full device-removed & timeout checks, then free staging buffer!
    void* wp = nullptr;
    if (FAILED(wUp->Map(0, nullptr, &wp))) { wUp->Release(); delete e; set_err(errBuf, errBufLen, "Map weight upload failed"); return nullptr; }
    memcpy(wp, wBlob.data(), wBlob.size());
    wUp->Unmap(0, nullptr);

    ID3D12GraphicsCommandList* upCmd = nullptr;
    if (FAILED(e->dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, e->allocX4, nullptr, IID_PPV_ARGS(&upCmd)))) {
        wUp->Release(); delete e; set_err(errBuf, errBufLen, "CreateCommandList failed"); return nullptr;
    }
    upCmd->CopyResource(e->wBuf, wUp);
    {
        D3D12_RESOURCE_BARRIER wbB{};
        wbB.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        wbB.Transition.pResource = e->wBuf;
        wbB.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        wbB.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST;
        wbB.Transition.StateAfter  = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        upCmd->ResourceBarrier(1, &wbB);
    }
    if (FAILED(upCmd->Close())) {
        upCmd->Release(); wUp->Release(); delete e; set_err(errBuf, errBufLen, "Upload cmd Close failed"); return nullptr;
    }
    {
        ID3D12CommandList* l[] = { upCmd };
        e->queue->ExecuteCommandLists(1, l);
        int upRc = e->wait_gpu_checked(15000);
        if (upRc != 0) {
            if (!e->gpuHung) { upCmd->Release(); wUp->Release(); }
            delete e;
            set_err(errBuf, errBufLen, "Weight upload GPU wait failed (device removed or timeout)");
            return nullptr;
        }
    }
    upCmd->Release();
    wUp->Release();

    // Persistently map lrUp, outRbX4, outRbX2
    D3D12_RANGE emptyRange{ 0, 0 };
    if (FAILED(e->lrUp->Map(0, &emptyRange, &e->lrMap)) ||
        FAILED(e->outRbX4->Map(0, nullptr, &e->outMapX4)) ||
        FAILED(e->outRbX2->Map(0, nullptr, &e->outMapX2))) {
        delete e; set_err(errBuf, errBufLen, "Persistent Map failed"); return nullptr;
    }

    WINKY_MARK("uploaded");
    // Pre-record BOTH chunked command-list sequences (x4 and x2) once!
    if (FAILED(e->allocX4->Reset()) ||
        !record_chunked_graph(e, e->allocX4, 4, e->cmdsX4) ||
        !record_chunked_graph(e, e->allocX2, 2, e->cmdsX2)) {
        delete e; set_err(errBuf, errBufLen, "Failed recording D3D12 chunked command lists"); return nullptr;
    }

    return e;
}

__declspec(dllexport) int WinkyD3D12_Run(void* handle, const float* lrNchw, int scale, uint8_t* outNchw) {
    if (!handle || !lrNchw || !outNchw || (scale != 2 && scale != 4)) return -1;
    auto* e = (WinkyD3D12Engine*)handle;
    if (e->gpuLost || e->gpuHung) return -10;

    memcpy(e->lrMap, lrNchw, e->lrBytes);
    auto& cmds = (scale == 4) ? e->cmdsX4 : e->cmdsX2;
    // Submit each short chunk separately (keeps every WDDM DMA packet well under 2 s TDR on slow iGPUs)
    // with 1-chunk pipelining so the GPU never bubbles between chunks while capping in-flight work to 2 chunks.
    UINT64 prevTarget = 0;
    for (auto* c : cmds) {
        ID3D12CommandList* l[] = { c };
        e->queue->ExecuteCommandLists(1, l);
        UINT64 curTarget = ++e->fenceVal;
        HRESULT hr = e->queue->Signal(e->fence, curTarget);
        if (FAILED(hr)) { e->gpuLost = true; return (int)hr; }
        if (prevTarget != 0) {
            int rc = e->wait_for_target(prevTarget, 15000);
            if (rc != 0) return rc;
        }
        prevTarget = curTarget;
    }
    if (prevTarget != 0) {
        int rc = e->wait_for_target(prevTarget, 15000);
        if (rc != 0) return rc;
    }

    if (scale == 4) memcpy(outNchw, e->outMapX4, e->outBytesX4);
    else            memcpy(outNchw, e->outMapX2, e->outBytesX2);
    return 0;
}

__declspec(dllexport) int WinkyD3D12_EstimateVramMiB(void* handle) {
    if (!handle) return 0;
    auto* e = (WinkyD3D12Engine*)handle;
    return (int)((e->totalVramBytes + (1024 * 1024 - 1)) / (1024 * 1024));
}

__declspec(dllexport) int WinkyD3D12_ChunkCount(void* handle, int scale) {
    if (!handle) return 0;
    auto* e = (WinkyD3D12Engine*)handle;
    return (int)(scale == 2 ? e->cmdsX2.size() : e->cmdsX4.size());
}

// Test helper: calls ID3D12Device5::RemoveDevice() ONLY on our own private ID3D12Device instance
// (no system-wide TDR) to verify device-removed detection and mid-photo fallback to DirectML.
__declspec(dllexport) int WinkyD3D12_DebugRemoveDevice(void* handle) {
    if (!handle) return -1;
    auto* e = (WinkyD3D12Engine*)handle;
    if (!e->dev) return -2;
    ID3D12Device5* dev5 = nullptr;
    HRESULT hr = e->dev->QueryInterface(IID_PPV_ARGS(&dev5));
    if (FAILED(hr) || !dev5) return (int)hr;
    dev5->RemoveDevice();
    dev5->Release();
    return 0;
}

__declspec(dllexport) void WinkyD3D12_Destroy(void* handle) {
    if (handle) delete (WinkyD3D12Engine*)handle;
}

} // extern "C"
