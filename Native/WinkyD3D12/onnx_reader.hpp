#pragma once
// Minimal zero-dependency ONNX protobuf initializer reader (FLOAT=1 and FLOAT16=10).
// Reads ModelProto.graph.initializer directly from WinkyUpscaler-*.onnx without external libraries.
#include <cstdint>
#include <cstring>
#include <fstream>
#include <string>
#include <unordered_map>
#include <vector>

namespace onnx_reader {

struct Tensor {
    std::string name;
    std::vector<int64_t> dims;
    int32_t data_type = 0; // 1 = FLOAT, 10 = FLOAT16
    std::vector<float> data;
};

static inline float f16_to_f32(uint16_t h) {
    uint32_t sign = (uint32_t(h) & 0x8000u) << 16;
    uint32_t exp  = (h >> 10) & 0x1Fu;
    uint32_t mant = h & 0x03FFu;
    uint32_t out;
    if (exp == 0) {
        if (mant == 0) out = sign;
        else {
            exp = 127 - 14;
            while ((mant & 0x0400u) == 0) { mant <<= 1; exp--; }
            mant &= 0x03FFu;
            out = sign | (exp << 23) | (mant << 13);
        }
    } else if (exp == 31) {
        out = sign | 0x7F800000u | (mant << 13);
    } else {
        out = sign | ((exp + 127 - 15) << 23) | (mant << 13);
    }
    float f;
    memcpy(&f, &out, 4);
    return f;
}

static inline uint16_t f32_to_f16(float f) {
    uint32_t x;
    memcpy(&x, &f, 4);
    uint32_t sign = (x >> 16) & 0x8000u;
    int32_t exp = int32_t((x >> 23) & 0xFFu) - 127 + 15;
    uint32_t mant = x & 0x007FFFFFu;
    if (exp <= 0) {
        if (exp < -10) return (uint16_t)sign;
        mant = (mant | 0x00800000u) >> (1 - exp);
        if ((mant & 0x00001000u) && ((mant & 0x00002FFFu) != 0)) mant += 0x00002000u;
        return (uint16_t)(sign | (mant >> 13));
    } else if (exp >= 31) {
        if (((x >> 23) & 0xFFu) == 0xFFu && mant != 0) return (uint16_t)(sign | 0x7E00u);
        return (uint16_t)(sign | 0x7BFFu);
    }
    uint32_t r = mant + 0x00000FFFu + ((mant >> 13) & 1u);
    if (r & 0x00800000u) { r = 0; exp++; if (exp >= 31) return (uint16_t)(sign | 0x7BFFu); }
    return (uint16_t)(sign | (uint32_t(exp) << 10) | (r >> 13));
}

struct Cursor {
    const uint8_t* p;
    const uint8_t* end;

    bool eof() const { return p >= end; }

    bool read_varint(uint64_t& out) {
        out = 0;
        int shift = 0;
        while (p < end && shift < 64) {
            uint8_t b = *p++;
            out |= uint64_t(b & 0x7Fu) << shift;
            if ((b & 0x80u) == 0) return true;
            shift += 7;
        }
        return false;
    }

    bool read_len_slice(Cursor& sub) {
        uint64_t len = 0;
        if (!read_varint(len) || len > uint64_t(end - p)) return false;
        sub = { p, p + len };
        p += len;
        return true;
    }

    bool skip_field(uint32_t wire) {
        uint64_t v = 0;
        switch (wire) {
            case 0: return read_varint(v);
            case 1: if (end - p < 8) return false; p += 8; return true;
            case 2: { Cursor sub{}; return read_len_slice(sub); }
            case 5: if (end - p < 4) return false; p += 4; return true;
            default: return false;
        }
    }
};

static bool parse_tensor(Cursor c, Tensor& t) {
    const uint8_t* rawPtr = nullptr;
    size_t rawLen = 0;
    std::vector<float> fdata;
    std::vector<uint16_t> hdata;

    while (!c.eof()) {
        uint64_t tag = 0;
        if (!c.read_varint(tag)) return false;
        uint32_t field = uint32_t(tag >> 3);
        uint32_t wire  = uint32_t(tag & 7u);
        if (field == 1) { // dims (int64 repeated)
            if (wire == 0) { uint64_t v; if (!c.read_varint(v)) return false; t.dims.push_back((int64_t)v); }
            else if (wire == 2) {
                Cursor sub{}; if (!c.read_len_slice(sub)) return false;
                while (!sub.eof()) { uint64_t v; if (!sub.read_varint(v)) return false; t.dims.push_back((int64_t)v); }
            } else return false;
        } else if (field == 2 && wire == 0) { // data_type
            uint64_t v; if (!c.read_varint(v)) return false;
            t.data_type = (int32_t)v;
        } else if (field == 4) { // float_data
            if (wire == 5) {
                if (c.end - c.p < 4) return false;
                float f; memcpy(&f, c.p, 4); c.p += 4; fdata.push_back(f);
            } else if (wire == 2) {
                Cursor sub{}; if (!c.read_len_slice(sub)) return false;
                size_t n = (sub.end - sub.p) / 4;
                size_t o = fdata.size(); fdata.resize(o + n);
                memcpy(fdata.data() + o, sub.p, n * 4);
            } else return false;
        } else if (field == 7) { // int32_data (used by some ONNX exporters for small FP16 tensors)
            if (wire == 0) { uint64_t v; if (!c.read_varint(v)) return false; hdata.push_back((uint16_t)v); }
            else if (wire == 2) {
                Cursor sub{}; if (!c.read_len_slice(sub)) return false;
                while (!sub.eof()) { uint64_t v; if (!sub.read_varint(v)) return false; hdata.push_back((uint16_t)v); }
            } else return false;
        } else if (field == 8 && wire == 2) { // name
            Cursor sub{}; if (!c.read_len_slice(sub)) return false;
            t.name.assign((const char*)sub.p, size_t(sub.end - sub.p));
        } else if (field == 9 && wire == 2) { // raw_data
            Cursor sub{}; if (!c.read_len_slice(sub)) return false;
            rawPtr = sub.p; rawLen = size_t(sub.end - sub.p);
        } else {
            if (!c.skip_field(wire)) return false;
        }
    }

    if (t.data_type == 1) { // FLOAT
        if (rawPtr && rawLen > 0) {
            t.data.resize(rawLen / 4);
            memcpy(t.data.data(), rawPtr, t.data.size() * 4);
        } else {
            t.data = std::move(fdata);
        }
    } else if (t.data_type == 10) { // FLOAT16
        if (rawPtr && rawLen > 0) {
            size_t n = rawLen / 2;
            t.data.resize(n);
            const uint16_t* s = (const uint16_t*)rawPtr;
            for (size_t i = 0; i < n; i++) t.data[i] = f16_to_f32(s[i]);
        } else if (!hdata.empty()) {
            t.data.resize(hdata.size());
            for (size_t i = 0; i < hdata.size(); i++) t.data[i] = f16_to_f32(hdata[i]);
        }
    }
    return true;
}

static bool load_initializers(const wchar_t* path, std::unordered_map<std::string, Tensor>& out, std::string& err) {
    FILE* fp = _wfopen(path, L"rb");
    if (!fp) { err = "Cannot open ONNX file"; return false; }
    _fseeki64(fp, 0, SEEK_END);
    int64_t sz = _ftelli64(fp);
    _fseeki64(fp, 0, SEEK_SET);
    if (sz <= 0 || sz > 256LL * 1024 * 1024) { fclose(fp); err = "Invalid ONNX file size"; return false; }
    std::vector<uint8_t> buf((size_t)sz);
    if (fread(buf.data(), 1, buf.size(), fp) != buf.size()) { fclose(fp); err = "Failed reading ONNX file"; return false; }
    fclose(fp);

    Cursor root{ buf.data(), buf.data() + buf.size() };
    bool foundGraph = false;
    while (!root.eof()) {
        uint64_t tag = 0;
        if (!root.read_varint(tag)) { err = "Corrupt ModelProto varint"; return false; }
        uint32_t field = uint32_t(tag >> 3), wire = uint32_t(tag & 7u);
        if (field == 7 && wire == 2) { // graph
            foundGraph = true;
            Cursor g{};
            if (!root.read_len_slice(g)) { err = "Corrupt GraphProto slice"; return false; }
            while (!g.eof()) {
                uint64_t gtag = 0;
                if (!g.read_varint(gtag)) { err = "Corrupt GraphProto varint"; return false; }
                uint32_t gfield = uint32_t(gtag >> 3), gwire = uint32_t(gtag & 7u);
                if (gfield == 5 && gwire == 2) { // initializer
                    Cursor tc{};
                    if (!g.read_len_slice(tc)) { err = "Corrupt TensorProto slice"; return false; }
                    Tensor t;
                    if (!parse_tensor(tc, t)) { err = "Failed parsing TensorProto"; return false; }
                    if (!t.name.empty() && (t.data_type == 1 || t.data_type == 10))
                        out[t.name] = std::move(t);
                } else {
                    if (!g.skip_field(gwire)) { err = "Corrupt GraphProto field"; return false; }
                }
            }
        } else {
            if (!root.skip_field(wire)) { err = "Corrupt ModelProto field"; return false; }
        }
    }
    if (!foundGraph) { err = "No GraphProto in ONNX"; return false; }
    return true;
}

} // namespace onnx_reader
