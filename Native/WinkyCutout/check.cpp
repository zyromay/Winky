// Standalone diagnostic. Defaults to WARP, with the debug layer when installed.
// Usage: check model.onnx input.raw output.raw [trace.bin | gpu] [runs] [lastNode]
#define WINKY_CHECK
#include "engine.cpp"
#include <d3d12sdklayers.h>
#include <fstream>
#include <string>

int main(int argc, char** argv) {
    if (argc < 4) return 1;
    SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);
    bool warp = argc < 5 || std::string(argv[4]) != "gpu";
    if (warp) {
        ComPtr<ID3D12Debug> debug;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&debug)))) {
            debug->EnableDebugLayer();
            puts("WARP debug layer enabled");
        } else puts("WARP debug layer unavailable");
    }
    std::ifstream model(argv[1], std::ios::binary | std::ios::ate);
    if (!model || model.tellg() != 92039064) return 2;
    std::vector<BYTE> bytes(model.tellg());
    model.seekg(0);
    model.read(reinterpret_cast<char*>(bytes.data()), bytes.size());
    std::vector<float> data(3*pixels), result(pixels);
    if (!std::ifstream(argv[2], std::ios::binary).read(reinterpret_cast<char*>(data.data()), inputBytes)) return 3;
    auto engine = std::unique_ptr<Engine, decltype(&destroy)>(new Engine(), destroy);
    auto start = Clock::now();
    auto elapsed = [&]() { return std::chrono::duration<double, std::milli>(Clock::now()-start).count(); };
    try {
        engine->init(bytes.data(), UINT(bytes.size()), warp, nullptr);
        printf("Open %.2f ms, longest %.3f ms\n", elapsed(), engine->longest);
        fflush(stdout);
        if (warp && argc >= 5) engine->trace = fopen(argv[4], "wb");
        if (argc >= 7) engine->stopAfter = atoi(argv[6]);
        for (int j = 0; j < (argc >= 6 ? atoi(argv[5]) : 1); ++j) {
            start = Clock::now();
            engine->longest = 0;
            engine->run(data.data(), result.data(), nullptr);
            printf("Run %d %.2f ms, longest %.3f ms, submissions %llu\n",
                   j, elapsed(), engine->longest, engine->ticket);
            fflush(stdout);
        }
        if (engine->trace) fclose(engine->trace);
        if (!engine->stopAfter)
            std::ofstream(argv[3],std::ios::binary).write(reinterpret_cast<char*>(result.data()),outputBytes);
    } catch (HRESULT hr) {
        printf("Failure %08lx at %llu after %.2f ms, longest %.3f ms\n", hr, engine->ticket, elapsed(), engine->longest);
        return 4;
    }
}
