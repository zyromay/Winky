#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dxgi1_6.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <future>
#include <memory>
#include <thread>
#include <vector>
#include "../WinkyD3D12/onnx_reader.hpp"

using Microsoft::WRL::ComPtr;

namespace {
struct Weight { UINT dst, offset, count, bytes, n, c, kernel; };
struct Op { UINT shader, groups, limit, node, count, args[15]; };
#include "plan.h"
#include "shaders.h"
static_assert(std::size(shaders) == Count);

using Cancel = int (__cdecl*)();
using Clock = std::chrono::steady_clock;
constexpr UINT pixels = 1024*1024;
constexpr UINT inputBytes = 3*pixels*sizeof(float);
constexpr UINT outputBytes = pixels*sizeof(float);
constexpr HRESULT cancelled = HRESULT_FROM_WIN32(ERROR_CANCELLED);

void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}

void poll(Cancel stop) {
    if (stop && stop()) throw cancelled;
}

ComPtr<ID3D12Device> createDevice(bool warp) {
    ComPtr<IDXGIFactory6> factory;
    check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
    ComPtr<IDXGIAdapter1> adapter;
    if (warp) {
        check(factory->EnumWarpAdapter(IID_PPV_ARGS(&adapter)));
    } else {
        check(factory->EnumAdapterByGpuPreference(0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE,
                                                 IID_PPV_ARGS(&adapter)));
        DXGI_ADAPTER_DESC1 desc{};
        check(adapter->GetDesc1(&desc));
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) throw DXGI_ERROR_UNSUPPORTED;
    }
    ComPtr<ID3D12Device> device;
    check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&device)));
    D3D12_FEATURE_DATA_SHADER_MODEL sm{D3D_SHADER_MODEL_6_0};
    check(device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm)));
    if (sm.HighestShaderModel < D3D_SHADER_MODEL_6_0) throw DXGI_ERROR_UNSUPPORTED;
    return device;
}

struct Engine {
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    static constexpr UINT depth = 3;
    ComPtr<ID3D12CommandAllocator> allocators[depth];
    ComPtr<ID3D12GraphicsCommandList> list;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> pipelines[Count];
    ComPtr<ID3D12Fence> fence;
    ComPtr<ID3D12Resource> arena, parameters, upload, readback;
    HANDLE event = nullptr;
    UINT64 ticket = 0;
    bool pending = false, integrated = false;
#ifdef WINKY_CHECK
    Clock::time_point submitted[depth]{};
    bool software = false;
    FILE* trace = nullptr;
    double longest = 0;
    int stopAfter = 0;
#endif

    ~Engine() { if (event) CloseHandle(event); }

    ComPtr<ID3D12Resource> buffer(UINT bytes, D3D12_HEAP_TYPE type, bool writable = false) {
        D3D12_HEAP_PROPERTIES heap{};
        heap.Type = type;
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = bytes;
        desc.Height = desc.DepthOrArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        if (writable) desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        auto initial = type == D3D12_HEAP_TYPE_UPLOAD ? D3D12_RESOURCE_STATE_GENERIC_READ :
                       type == D3D12_HEAP_TYPE_READBACK ? D3D12_RESOURCE_STATE_COPY_DEST :
                       D3D12_RESOURCE_STATE_COMMON;
        ComPtr<ID3D12Resource> resource;
        check(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, initial,
                                               nullptr, IID_PPV_ARGS(&resource)));
        return resource;
    }

    void wait(UINT64 target) {
        bool waited = fence->GetCompletedValue() < target;
        if (waited) {
            check(fence->SetEventOnCompletion(target, event));
            if (WaitForSingleObject(event, 5000) != WAIT_OBJECT_0) {
                check(device->GetDeviceRemovedReason());
                throw HRESULT_FROM_WIN32(WAIT_TIMEOUT);
            }
        }
        UINT64 done = fence->GetCompletedValue();
        pending = done < ticket;
        check(device->GetDeviceRemovedReason());
        if (done < target || done == UINT64_MAX) throw DXGI_ERROR_DEVICE_REMOVED;
#ifdef WINKY_CHECK
        if (!waited) return;
        double ms = std::chrono::duration<double, std::milli>(Clock::now()-submitted[(target-1)%depth]).count();
        longest = std::max(longest, ms);
        if (!software && ms > 45) throw HRESULT_FROM_WIN32(WAIT_TIMEOUT);
#endif
    }

    // Keep enough allocators for the CPU to record ahead without resetting one still in use.
    // Buffers promote from COMMON and decay at the end of each submission.
    void begin() {
        if (pending && ticket >= depth) wait(ticket-depth+1);
        auto allocator = allocators[ticket%depth].Get();
        check(allocator->Reset());
        check(list->Reset(allocator, nullptr));
    }

    void submit(bool synchronous = true) {
        check(list->Close());
        ID3D12CommandList* batch[] = {list.Get()};
#ifdef WINKY_CHECK
        submitted[ticket%depth] = Clock::now();
#endif
        pending = true;
        queue->ExecuteCommandLists(1, batch);
        check(queue->Signal(fence.Get(), ++ticket));
        if (synchronous) wait(ticket);
    }

    void checkCancellation(Cancel stop) {
        if (stop && stop()) {
            if (pending) wait(ticket);
            throw cancelled;
        }
    }

    void copy(ID3D12Resource* target, UINT offset, const void* data, UINT bytes) {
        if (pending) wait(ticket);
        void* mapped;
        D3D12_RANGE empty{0,0};
        check(upload->Map(0, &empty, &mapped));
        memcpy(mapped, data, bytes);
        D3D12_RANGE written{0,bytes};
        upload->Unmap(0, &written);
        begin();
        list->CopyBufferRegion(target, offset, upload.Get(), 0, bytes);
        submit();
    }

    // Each chunk contains whole tensors. Two CPU workers pack future chunks
    // while the submitting thread copies the previous one to the GPU.
    static std::vector<float> pack(const BYTE* model, UINT length, const Weight* first, const Weight* end) {
        static const auto half = [] {
            std::array<float, 65536> table;
            for (UINT i = 0; i < table.size(); ++i) table[i] = onnx_reader::f16_to_f32(uint16_t(i));
            return table;
        }();
        UINT base = first->dst;
        std::vector<float> packed(end[-1].dst + end[-1].count - base);
        for (auto it = first; it != end; ++it) {
            const auto& t = *it;
            if (t.offset + t.count*t.bytes > length || t.dst + t.count > weights) throw E_INVALIDARG;
            float* dst = packed.data()+(t.dst-base);
            const BYTE* src = model+t.offset;
            auto value = [&](UINT index) {
                if (t.bytes == 2) {
                    uint16_t bits;
                    memcpy(&bits, src+index*2, 2);
                    return half[bits];
                }
                float f;
                memcpy(&f, src+index*4, 4);
                return f;
            };
            if (t.n == 0) {
                for (UINT i = 0; i < t.count; ++i) dst[i] = value(i);
            } else {
                // OIHW to HWIO for the implicit and sampled GEMMs.
                UINT taps = t.kernel*t.kernel;
                for (UINT tap = 0; tap < taps; ++tap)
                    for (UINT c = 0; c < t.c; ++c)
                        for (UINT n = 0; n < t.n; ++n)
                            *dst++ = value((n*t.c+c)*taps+tap);
            }
        }
        return packed;
    }

    void load(const BYTE* model, UINT length, Cancel stop) {
        const Weight* next = tensors;
        std::future<std::vector<float>> packed[2];
        UINT offsets[2]{};
        auto start = [&](UINT slot) {
            if (next == std::end(tensors)) return;
            const Weight* first = next;
            while (next != std::end(tensors) && (next->dst + next->count - first->dst)*4 <= inputBytes)
                ++next;
            if (first == next) throw E_INVALIDARG;
            offsets[slot] = first->dst*4;
            packed[slot] = std::async(std::launch::async, pack, model, length, first, next);
        };
        start(0);
        start(1);
        for (UINT slot = 0; packed[slot].valid(); slot ^= 1) {
            poll(stop);
            auto chunk = packed[slot].get();
            UINT offset = offsets[slot];
            start(slot);
            copy(parameters.Get(), offset, chunk.data(), UINT(chunk.size()*4));
        }
    }

    void init(const BYTE* model, UINT length, bool warp, Cancel stop) {
#ifdef WINKY_CHECK
        software = warp;
#endif
#ifdef WINKY_TRACE
        auto tInit = Clock::now();
        auto tPrev = tInit;
        auto mark = [&](const char* what) {
            auto now = Clock::now();
            printf("  [trace] %-18s %6.1f ms (total %6.1f ms)\n", what,
                std::chrono::duration<double,std::milli>(now - tPrev).count(),
                std::chrono::duration<double,std::milli>(now - tInit).count());
            fflush(stdout);
            tPrev = now;
        };
        static const char* shaderNames[] = {"Attention","Element","Gemm","Norm","Output","Pool","Sample"};
#else
        auto mark = [](const char*){};
#endif
        device = createDevice(warp);
        D3D12_FEATURE_DATA_ARCHITECTURE architecture{};
        check(device->CheckFeatureSupport(D3D12_FEATURE_ARCHITECTURE, &architecture, sizeof(architecture)));
        integrated = !warp && architecture.UMA;
        mark("device");
        D3D12_COMMAND_QUEUE_DESC q{};
        q.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
        check(device->CreateCommandQueue(&q, IID_PPV_ARGS(&queue)));
        for (auto& allocator : allocators)
            check(device->CreateCommandAllocator(q.Type, IID_PPV_ARGS(&allocator)));
        check(device->CreateCommandList(0, q.Type, allocators[0].Get(), nullptr, IID_PPV_ARGS(&list)));
        check(list->Close());
        check(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)));
        event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!event) throw HRESULT_FROM_WIN32(GetLastError());

        D3D12_ROOT_PARAMETER params[3]{};
        params[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
        params[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
        params[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        params[2].Constants.Num32BitValues = 16;
#ifdef WINKY_COLD
        // Tests only: defeats the driver's shader cache so cold PSO compile time can be measured.
        params[2].Constants.Num32BitValues = 16 + (GetTickCount() / 50) % 40;
#endif
        D3D12_ROOT_SIGNATURE_DESC signature{};
        signature.NumParameters = 3;
        signature.pParameters = params;
        ComPtr<ID3DBlob> blob;
        check(D3D12SerializeRootSignature(&signature, D3D_ROOT_SIGNATURE_VERSION_1, &blob, nullptr));
        check(device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&root)));
        mark("queue+root");

        // Start the largest PSOs first. ID3D12Device supports concurrent pipeline creation.
        // All futures join before returning or unwinding this scope.
        constexpr UINT order[] = {Gemm, Attention, Element, Output, Sample, Norm, Pool};
        static_assert(std::size(order) == Count);
        std::atomic<UINT> next{0};
        UINT hw = std::thread::hardware_concurrency();
        UINT nWorkers = std::min<UINT>(Count, std::max<UINT>(2u, hw > 1 ? hw - 1 : 2u));
        std::vector<std::future<void>> workers;
        workers.reserve(nWorkers);
        for (UINT w = 0; w < nWorkers; ++w) {
            poll(stop);
            workers.push_back(std::async(std::launch::async, [&] {
                for (UINT i; (i = next.fetch_add(1)) < Count;) {
                    UINT j = order[i];
                    D3D12_COMPUTE_PIPELINE_STATE_DESC desc{};
                    desc.pRootSignature = root.Get();
                    desc.CS = shaders[j];
#ifdef WINKY_TRACE
                    auto tp0 = Clock::now();
#endif
                    check(device->CreateComputePipelineState(&desc, IID_PPV_ARGS(&pipelines[j])));
#ifdef WINKY_TRACE
                    double pms = std::chrono::duration<double, std::milli>(Clock::now() - tp0).count();
                    printf("    pso %-10s %6.1f ms (%u bytes)\n", shaderNames[j], pms, (unsigned)shaders[j].BytecodeLength);
                    fflush(stdout);
#endif
                }
            }));
        }
        arena = buffer(capacity*4, D3D12_HEAP_TYPE_DEFAULT, true);
        parameters = buffer(weights*4, D3D12_HEAP_TYPE_DEFAULT);
        upload = buffer(inputBytes, D3D12_HEAP_TYPE_UPLOAD);
        readback = buffer(outputBytes, D3D12_HEAP_TYPE_READBACK);
        mark("buffers");
        load(model, length, stop);
        mark("load_weights");
        for (auto& worker : workers) worker.get();
        mark("psos_joined");
        poll(stop);
    }

    void download(void* result, UINT bytes) {
        void* mapped;
        D3D12_RANGE region{0,bytes}, empty{0,0};
        check(readback->Map(0, &region, &mapped));
        memcpy(result, mapped, bytes);
        readback->Unmap(0, &empty);
    }

#ifdef WINKY_CHECK
    void capture(const Op& op) {
        if (!trace || op.shader == Sample) return;
        if (pending) wait(ticket);
        begin();
        float samples[128];
        for (UINT j = 0; j < 128; ++j) {
            UINT offset = op.args[0]+UINT(UINT64(j)*(op.count-1)/127);
            list->CopyBufferRegion(readback.Get(), j*4, arena.Get(), offset*4, 4);
        }
        submit();
        download(samples, sizeof(samples));
        fwrite(&op.node, 4, 1, trace);
        fwrite(samples, sizeof(samples), 1, trace);
        fflush(trace);
    }
#endif

    void run(const float* data, float* result, Cancel stop) {
        checkCancellation(stop);
        copy(arena.Get(), input*4, data, inputBytes);

        // Batch small dispatches within a bounded work budget per submission.
        // Integrated adapters use a quarter slice limit and flush synchronously.
        bool open = false;
        UINT batchCost = 0, batchCount = 0;
        UINT lastShader = Count;
        bool needBarrier = false;
        const UINT budgetCap = integrated ? 1024u : 2048u;
        D3D12_RESOURCE_BARRIER uavBarrier{};
        uavBarrier.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        uavBarrier.UAV.pResource = arena.Get();

        auto flush = [&](bool synchronous) {
            if (!open) return;
            list->ResourceBarrier(1, &uavBarrier);
            submit(synchronous);
            open = false;
            batchCost = 0;
            batchCount = 0;
            lastShader = Count;
            needBarrier = false;
        };

        for (const auto& op : plan) {
            // Quarter the per-submit budget for low-power integrated adapters.
            UINT limit = integrated ? std::max(1u, op.limit / 4) : op.limit;
            for (UINT p = 0; p < op.groups; p += limit) {
                UINT chunk = std::min(limit, op.groups - p);
                UINT cost = std::max(1u, (chunk * 1024u + limit - 1) / limit);
                if (open && (batchCost + cost > budgetCap || batchCount >= 24u)) {
                    flush(integrated);
                }
                if (!open) {
                    checkCancellation(stop);
                    begin();
                    list->SetComputeRootSignature(root.Get());
                    list->SetComputeRootUnorderedAccessView(0, arena->GetGPUVirtualAddress());
                    list->SetComputeRootShaderResourceView(1, parameters->GetGPUVirtualAddress());
                    open = true;
                    needBarrier = false;
                    lastShader = Count;
                }
                if (needBarrier) {
                    list->ResourceBarrier(1, &uavBarrier);
                }
                if (lastShader != op.shader) {
                    list->SetPipelineState(pipelines[op.shader].Get());
                    lastShader = op.shader;
                }
                list->SetComputeRoot32BitConstants(2, 15, op.args, 0);
                list->SetComputeRoot32BitConstant(2, p, 15);
                list->Dispatch(chunk, 1, 1);
                batchCost += cost;
                batchCount++;
                // Intra-op chunks write disjoint output slices; barrier only after the last chunk.
                needBarrier = (p + chunk >= op.groups);
            }
#ifdef WINKY_CHECK
            if (trace || stopAfter == int(op.node)) flush(true);
            capture(op);
            if (stopAfter == int(op.node)) return;
#endif
        }
        flush(true);
        checkCancellation(stop);
        begin();
        list->CopyBufferRegion(readback.Get(), 0, arena.Get(), output*4, outputBytes);
        submit();
        download(result, outputBytes);
    }
};

// On an indeterminate timeout the driver may still be using the buffers.
// Quarantine this one instance instead of freeing in-flight resources.
void destroy(Engine* e) {
    if (!e || !e->pending || FAILED(e->device->GetDeviceRemovedReason())) delete e;
}
}

#define API extern "C" __declspec(dllexport)
API HRESULT __cdecl CutoutCreate(const BYTE* model, UINT length, Cancel stop, Engine** handle) {
    if (!model || !handle) return E_INVALIDARG;
    *handle = nullptr;
    std::unique_ptr<Engine, decltype(&destroy)> engine(nullptr, destroy);
    try {
        engine.reset(new Engine());
#ifdef WINKY_WARP_ONLY
        constexpr bool warp = true;
#else
        constexpr bool warp = false;
#endif
        engine->init(model, length, warp, stop);
        *handle = engine.release();
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

API HRESULT __cdecl CutoutRun(Engine* engine, const float* data, float* result, Cancel stop) {
    if (!engine || !data || !result) return E_INVALIDARG;
    try {
        engine->run(data, result, stop);
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

API void __cdecl CutoutDestroy(Engine* engine) { destroy(engine); }
