/*
 * pvhevc — D3D11VA hardware decoding for the PhotoViewer HEVC still decoder.
 *
 * Windows-only companion to pvhevc.c: wraps an AVHWDeviceType_D3D11VA device
 * around a caller-owned ID3D11Device and returns decoded pictures as NV12 /
 * P010 texture slices, so HEIF tiles can be composited without leaving GPU
 * memory.  Linked into pvhevc.dll only; the Android build keeps the software
 * decoder.
 */

#include "pvhevc.h"

#if defined(_WIN32)

#define COBJMACROS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>

#include <stdio.h>
#include <string.h>

#include <libavcodec/avcodec.h>
#include <libavutil/error.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/log.h>
#include <libavutil/pixfmt.h>

typedef struct PvHevcD3d11Context {
    AVCodecContext *avctx;
    AVFrame        *frame;      /* holds the current picture, and its texture */
    AVFrame        *scratch;    /* drained frames we discard */
    AVPacket       *pkt;
    char            err[256];
    int             draining;   /* decoder already saw a flush packet */
} PvHevcD3d11Context;

static void pv_d3d11_set_error(PvHevcD3d11Context *c, const char *what, int averr)
{
    char detail[160] = "";

    if (!c)
        return;
    if (averr < 0)
        av_strerror(averr, detail, sizeof(detail));
    if (detail[0])
        snprintf(c->err, sizeof(c->err), "%s: %s (%d)", what, detail, averr);
    else
        snprintf(c->err, sizeof(c->err), "%s", what);
}

/* See pvhevc.c: FFmpeg logging is process-wide, so silencing it is a
 * one-time, idempotent operation. */
static void pv_d3d11_quiet_logs_once(void)
{
    static volatile long done = 0;

    if (InterlockedCompareExchange(&done, 1, 0) != 0)
        return;
    av_log_set_level(AV_LOG_ERROR);
}

/* Hardware output only: FFmpeg offers AV_PIX_FMT_D3D11VA_VLD first, but that
 * legacy surface format cannot be sampled as a texture and is not our
 * contract.  Returning AV_PIX_FMT_NONE makes decoding fail instead of
 * handing a software frame to a caller that expects GPU memory. */
static enum AVPixelFormat pv_d3d11_get_format(AVCodecContext *avctx,
                                              const enum AVPixelFormat *pix_fmts)
{
    const enum AVPixelFormat *p;

    /* Only Main, Main 10, and Main Still Picture (intra-only subset of Main
     * used by HEIF cameras/encoders) are accepted on the D3D11VA path. */
    if (avctx->profile != AV_PROFILE_HEVC_MAIN &&
        avctx->profile != AV_PROFILE_HEVC_MAIN_10 &&
        avctx->profile != AV_PROFILE_HEVC_MAIN_STILL_PICTURE) {
        pv_d3d11_set_error((PvHevcD3d11Context *)avctx->opaque,
                           "HEVC profile is not supported by D3D11VA hardware decoding", 0);
        return AV_PIX_FMT_NONE;
    }

    for (p = pix_fmts; *p != AV_PIX_FMT_NONE; p++) {
        if (*p == AV_PIX_FMT_D3D11)
            return AV_PIX_FMT_D3D11;
    }

    pv_d3d11_set_error((PvHevcD3d11Context *)avctx->opaque,
                       "D3D11VA HEVC hardware decoding is unavailable for this stream", 0);
    av_log(avctx, AV_LOG_ERROR, "HEVC decoder offered no AV_PIX_FMT_D3D11 output\n");
    return AV_PIX_FMT_NONE;
}

PV_API void *pv_hevc_d3d11_device_create(void *d3d11_device, int32_t bind_srv)
{
    AVBufferRef *dev_ref;
    AVHWDeviceContext *dev;
    AVD3D11VADeviceContext *hwctx;
    ID3D11Device *device = (ID3D11Device *)d3d11_device;

    if (!device)
        return NULL;

    dev_ref = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
    if (!dev_ref)
        return NULL;

    dev   = (AVHWDeviceContext *)dev_ref->data;
    hwctx = (AVD3D11VADeviceContext *)dev->hwctx;

    /* The hwcontext owns this reference from here on.  d3d11va_device_uninit()
     * releases it when the buffer is freed, including the error path below. */
    ID3D11Device_AddRef(device);
    hwctx->device = device;
    if (bind_srv != 0)
        hwctx->BindFlags = D3D11_BIND_SHADER_RESOURCE;

    if (av_hwdevice_ctx_init(dev_ref) < 0) {
        /* av_hwdevice_ctx_init() keeps the context allocated when device_init
         * fails, so unref runs d3d11va_device_uninit() and drops the reference
         * taken above; releasing device here as well would double free it. */
        av_buffer_unref(&dev_ref);
        return NULL;
    }

    return dev_ref;
}

PV_API void pv_hevc_d3d11_device_free(void *hwdev)
{
    AVBufferRef *ref = (AVBufferRef *)hwdev;

    if (!ref)
        return;
    av_buffer_unref(&ref);
}

PV_API void *pv_hevc_d3d11_open(void *hwdev)
{
    const AVCodec *codec;
    PvHevcD3d11Context *c;
    int ret;

    if (!hwdev)
        return NULL;
    pv_d3d11_quiet_logs_once();

    codec = avcodec_find_decoder(AV_CODEC_ID_HEVC);
    if (!codec)
        return NULL;

    c = (PvHevcD3d11Context *)calloc(1, sizeof(*c));
    if (!c)
        return NULL;

    c->avctx   = avcodec_alloc_context3(codec);
    c->frame   = av_frame_alloc();
    c->scratch = av_frame_alloc();
    c->pkt     = av_packet_alloc();
    if (!c->avctx || !c->frame || !c->scratch || !c->pkt)
        goto fail;

    c->avctx->hw_device_ctx = av_buffer_ref((AVBufferRef *)hwdev);
    if (!c->avctx->hw_device_ctx) {
        pv_d3d11_set_error(c, "av_buffer_ref(hw_device_ctx) failed", AVERROR(ENOMEM));
        goto fail;
    }

    /* D3D11VA decoding is single-threaded inside FFmpeg; callers parallelise
     * across tiles instead.  ALLOW_PROFILE_MISMATCH lets HEIF Main Still Picture
     * (profile_idc=3, a strict intra subset of Main) match DXVA HEVC Main while
     * pv_d3d11_get_format() strictly gates the allowed profiles. */
    c->avctx->thread_count   = 1;
    c->avctx->thread_type    = 0;
    c->avctx->hwaccel_flags |= AV_HWACCEL_FLAG_ALLOW_PROFILE_MISMATCH;
    c->avctx->get_format     = pv_d3d11_get_format;
    c->avctx->opaque         = c;

    ret = avcodec_open2(c->avctx, codec, NULL);
    if (ret < 0) {
        pv_d3d11_set_error(c, "avcodec_open2 failed", ret);
        goto fail;
    }
    return c;

fail:
    if (c->pkt)
        av_packet_free(&c->pkt);
    if (c->scratch)
        av_frame_free(&c->scratch);
    if (c->frame)
        av_frame_free(&c->frame);
    if (c->avctx)
        avcodec_free_context(&c->avctx);
    free(c);
    return NULL;
}

PV_API int32_t pv_hevc_d3d11_decode(void *ctx, const uint8_t *annexb, int32_t length,
                                    pv_hevc_d3d11_frame *out)
{
    PvHevcD3d11Context *c = (PvHevcD3d11Context *)ctx;
    ID3D11Texture2D *texture;
    D3D11_TEXTURE2D_DESC desc;
    intptr_t array_slice;
    int32_t width, height;
    int32_t bit_depth;
    int ret;

    if (!out)
        return AVERROR(EINVAL);
    memset(out, 0, sizeof(*out));
    if (!c || !annexb || length <= 0) {
        if (c)
            pv_d3d11_set_error(c, "invalid arguments", AVERROR(EINVAL));
        return AVERROR(EINVAL);
    }
    c->err[0] = '\0';

    /* Releasing the previous picture is what makes the documented lifetime
     * ("valid until the next pv_hevc_d3d11_decode") true: the texture returns
     * to the decoder's pool.  As in pvhevc.c, avoid avcodec_flush_buffers on
     * the common path so the surface pool is not torn down and re-committed
     * for every still picture. */
    av_frame_unref(c->frame);

    if (c->draining) {
        /* Previous picture needed a drain; FFmpeg requires a reset before reuse. */
        avcodec_flush_buffers(c->avctx);
        c->draining = 0;
    }

    ret = av_new_packet(c->pkt, length);
    if (ret < 0) {
        pv_d3d11_set_error(c, "av_new_packet failed", ret);
        return ret;
    }
    memcpy(c->pkt->data, annexb, (size_t)length);

    for (;;) {
        ret = avcodec_send_packet(c->avctx, c->pkt);
        if (ret != AVERROR(EAGAIN))
            break;
        /* Decoder wants us to consume before accepting more input. */
        av_frame_unref(c->scratch);
        if (avcodec_receive_frame(c->avctx, c->scratch) < 0)
            break;
    }
    av_packet_unref(c->pkt);
    if (ret < 0 && ret != AVERROR_EOF) {
        /* get_format() may already have recorded the precise reason. */
        if (!c->err[0])
            pv_d3d11_set_error(c, "avcodec_send_packet failed", ret);
        return ret;
    }

    /* A still picture is a single access unit and comes straight out of the
     * decoder.  Only when the decoder decides to buffer it do we flush with a
     * null packet; that path also tells the next call to reset the decoder. */
    ret = avcodec_receive_frame(c->avctx, c->frame);
    if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) {
        int fret = avcodec_send_packet(c->avctx, NULL);
        if (fret < 0 && fret != AVERROR_EOF) {
            pv_d3d11_set_error(c, "flush failed", fret);
            return fret;
        }
        c->draining = 1;
        ret = avcodec_receive_frame(c->avctx, c->frame);
    }
    if (ret < 0) {
        pv_d3d11_set_error(c, "no frame produced", ret);
        return ret;
    }

    if (c->frame->format != AV_PIX_FMT_D3D11 || !c->frame->data[0]) {
        pv_d3d11_set_error(c, "decoder did not return a D3D11 texture", 0);
        return AVERROR(ENOSYS);
    }

    texture     = (ID3D11Texture2D *)c->frame->data[0];
    array_slice = (intptr_t)c->frame->data[1];

    memset(&desc, 0, sizeof(desc));
    ID3D11Texture2D_GetDesc(texture, &desc);

    switch (desc.Format) {
    case DXGI_FORMAT_NV12:
        bit_depth = 8;
        break;
    case DXGI_FORMAT_P010:
        bit_depth = 10;
        break;
    default:
        pv_d3d11_set_error(c, "unsupported D3D11 texture format (expected NV12 or P010)", 0);
        return AVERROR(ENOSYS);
    }

    if (array_slice < 0 || (UINT)array_slice >= desc.ArraySize) {
        pv_d3d11_set_error(c, "decoded texture slice is out of range", 0);
        return AVERROR_EXTERNAL;
    }

    /* ff_dxva2_common_end_frame() already applied the conformance window's
     * right/bottom offsets to the frame size and zeroed them; left/top stay
     * for the caller to sample.  Subtracting both pairs covers either state. */
    {
        int64_t w = (int64_t)c->frame->width  - (int64_t)c->frame->crop_left -
                    (int64_t)c->frame->crop_right;
        int64_t h = (int64_t)c->frame->height - (int64_t)c->frame->crop_top  -
                    (int64_t)c->frame->crop_bottom;

        if (w <= 0 || h <= 0 || w > (int64_t)desc.Width || h > (int64_t)desc.Height) {
            pv_d3d11_set_error(c, "decoded picture size is inconsistent with its texture", 0);
            return AVERROR_EXTERNAL;
        }
        width  = (int32_t)w;
        height = (int32_t)h;
    }

    out->texture       = texture;
    out->array_slice   = (int32_t)array_slice;
    out->dxgi_format   = (int32_t)desc.Format;
    out->width         = width;
    out->height        = height;
    out->coded_width   = (int32_t)desc.Width;
    out->coded_height  = (int32_t)desc.Height;
    out->bit_depth     = bit_depth;
    out->chroma_format = 1;
    out->full_range    = c->frame->color_range == AVCOL_RANGE_JPEG ? 1 : 0;

    out->matrix = c->frame->colorspace != AVCOL_SPC_UNSPECIFIED
                      ? c->frame->colorspace
                      : c->avctx->colorspace;
    out->primaries = c->frame->color_primaries != AVCOL_PRI_UNSPECIFIED
                         ? c->frame->color_primaries
                         : c->avctx->color_primaries;
    out->transfer = c->frame->color_trc != AVCOL_TRC_UNSPECIFIED
                        ? c->frame->color_trc
                        : c->avctx->color_trc;
    return 0;
}

PV_API void pv_hevc_d3d11_close(void *ctx)
{
    PvHevcD3d11Context *c = (PvHevcD3d11Context *)ctx;

    if (!c)
        return;
    if (c->pkt)
        av_packet_free(&c->pkt);
    if (c->scratch)
        av_frame_free(&c->scratch);
    if (c->frame)
        av_frame_free(&c->frame);
    if (c->avctx)
        avcodec_free_context(&c->avctx);
    free(c);
}

PV_API const char *pv_hevc_d3d11_last_error(void *ctx)
{
    PvHevcD3d11Context *c = (PvHevcD3d11Context *)ctx;

    return c ? c->err : "";
}

#endif /* _WIN32 */
