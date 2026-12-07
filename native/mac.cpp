#include <stddef.h>
#ifdef _WIN32
#define SG_EXPORT extern "C" __declspec(dllexport)
#else
#define SG_EXPORT extern "C" __attribute__((visibility("default")))
#endif
// Canonical 48-bit MAC parsing, shared by all vendor table adapters through a C ABI.
// Returns 1 only for unicast device addresses, 0 for invalid/broadcast/multicast.
SG_EXPORT int sg_normalize_mac(const char* input, char* output, size_t capacity) {
    if (!input || !output || capacity < 18) return 0;
    unsigned char bytes[6]{};
    int digits = 0;
    for (const auto* p = input; *p; ++p) {
        const unsigned char c = static_cast<unsigned char>(*p);
        int v = c >= '0' && c <= '9' ? c - '0' :
                c >= 'a' && c <= 'f' ? c - 'a' + 10 :
                c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
        if (v < 0) { if (c == ':' || c == '-' || c == '.' || c == ' ') continue; return 0; }
        if (digits >= 12) return 0;
        const int index = digits / 2;
        bytes[index] = static_cast<unsigned char>((bytes[index] << 4) | v);
        ++digits;
    }
    if (digits != 12 || (bytes[0] & 1)) return 0;
    bool nonzero = false;
    for (auto b : bytes) nonzero |= b != 0;
    if (!nonzero) return 0;
    constexpr char hex[] = "0123456789ABCDEF";
    for (int i = 0; i < 6; ++i) {
        output[i * 3] = hex[bytes[i] >> 4];
        output[i * 3 + 1] = hex[bytes[i] & 15];
        output[i * 3 + 2] = i == 5 ? '\0' : ':';
    }
    return 1;
}
