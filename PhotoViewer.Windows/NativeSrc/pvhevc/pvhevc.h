/*
 * pvhevc — minimal FFmpeg-backed HEVC still-picture decoder for PhotoViewer.
 *
 * One pv_hevc context decodes one access unit (a complete still picture) at a
 * time.  A context is not thread safe; use one context per thread.
 */
#ifndef PVHEVC_H
#define PVHEVC_H

#include <stdint.h>

#if defined(_WIN32)
#define PV_API __declspec(dllexport)
#elif defined(__GNUC__) || defined(__clang__)
#define PV_API __attribute__((visibility("default")))
#else
#define PV_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct pv_hevc_frame {
    int32_t width, height;          /* decoded picture size after conformance-window crop */
    int32_t bit_depth;              /* 8, 10, 12 */
    int32_t chroma_format;          /* 0 = mono(gray), 1 = 4:2:0, 2 = 4:2:2, 3 = 4:4:4 */
    const uint8_t* planes[3];       /* Y, Cb, Cr; uint8 when bit_depth==8 else LE uint16 */
    int32_t strides[3];             /* bytes per row */
    int32_t full_range;             /* 1 = full (pc/jpeg) range per bitstream VUI, 0 = limited/unspecified */
    int32_t matrix, primaries, transfer; /* ISO/IEC 23091-2 code points from VUI (2 = unspecified) */
} pv_hevc_frame;

/* Returns LIBAVCODEC_VERSION_INT of the statically linked FFmpeg. */
PV_API int32_t pv_hevc_version(void);

/* threads: avctx->thread_count (1 = single thread; caller parallelises across tiles). */
PV_API void* pv_hevc_open(int32_t threads);

/*
 * input: one complete still picture as an Annex-B byte stream
 *        (VPS/SPS/PPS + slice NALs with 00 00 00 01 start codes).
 * Returns 0 on success, negative AVERROR on failure.
 * out->planes stay valid until the next pv_hevc_decode or pv_hevc_close.
 */
PV_API int32_t pv_hevc_decode(void* ctx, const uint8_t* annexb, int32_t length, pv_hevc_frame* out);

PV_API void pv_hevc_close(void* ctx);

/* Human readable message for the last failure on this context; "" if none. */
PV_API const char* pv_hevc_last_error(void* ctx);

#if defined(_WIN32)
/*
 * D3D11VA hardware decoding on a caller-owned ID3D11Device.
 *
 * The decoded picture stays in GPU memory as a single NV12 / P010 texture
 * slice; nothing is copied back to system memory.  A hardware context is
 * created once per device and reused.  The decoder is strictly limited to
 * GPU output: when the bitstream or driver cannot be decoded in hardware the
 * decode call fails instead of silently falling back to the CPU path.
 */
typedef struct pv_hevc_d3d11_frame {
    void*   texture;        /* ID3D11Texture2D* (owned by ctx until next decode/close) */
    int32_t array_slice;    /* subresource array slice index */
    int32_t dxgi_format;    /* DXGI_FORMAT_NV12 (103) or DXGI_FORMAT_P010 (104) */
    int32_t width, height;  /* decoded picture size after conformance-window crop */
    int32_t coded_width, coded_height; /* underlying texture surface dimensions */
    int32_t bit_depth;      /* 8 or 10 */
    int32_t chroma_format;  /* 1 = 4:2:0 */
    int32_t full_range;     /* 1 = full range, 0 = limited/unspecified */
    int32_t matrix, primaries, transfer; /* ISO/IEC 23091-2 VUI code points */
} pv_hevc_d3d11_frame;

/*
 * Wraps d3d11_device (ID3D11Device*) in an AVHWDeviceType_D3D11VA context and
 * takes its own reference.  bind_srv != 0 adds D3D11_BIND_SHADER_RESOURCE to
 * the decoded texture bind flags.  Returns NULL when the device cannot drive
 * D3D11VA video decoding.
 */
PV_API void*       pv_hevc_d3d11_device_create(void* d3d11_device, int32_t bind_srv);
PV_API void        pv_hevc_d3d11_device_free(void* hwdev);

/* One decoder context per device; not thread safe. */
PV_API void*       pv_hevc_d3d11_open(void* hwdev);

/*
 * input: one complete still picture as an Annex-B byte stream.
 * Returns 0 on success, negative AVERROR on failure (including every case
 * where hardware decoding is unavailable).  out->texture stays valid until
 * the next pv_hevc_d3d11_decode or pv_hevc_d3d11_close.
 */
PV_API int32_t     pv_hevc_d3d11_decode(void* ctx, const uint8_t* annexb, int32_t length, pv_hevc_d3d11_frame* out);
PV_API void        pv_hevc_d3d11_close(void* ctx);

/* Human readable message for the last failure on this context; "" if none. */
PV_API const char* pv_hevc_d3d11_last_error(void* ctx);
#endif /* _WIN32 */

#ifdef __cplusplus
}
#endif

#endif /* PVHEVC_H */
