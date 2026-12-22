#ifndef PVRAWDEVELOP_H
#define PVRAWDEVELOP_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32) && !defined(PVRAWDEVELOP_STATIC)
#define PV_API __declspec(dllimport)
#else
#define PV_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct pv_context pv_context;
typedef struct pv_photo pv_photo;
typedef struct pv_image pv_image;
typedef struct pv_renderer pv_renderer;
typedef struct pv_export pv_export;
typedef struct pv_cancel pv_cancel;

typedef int32_t pv_status;

#define PV_STATUS_OK 0
#define PV_STATUS_CANCELLED 1
#define PV_STATUS_INVALID_ARGUMENT 2
#define PV_STATUS_INVALID_HANDLE 3
#define PV_STATUS_INVALID 4
#define PV_STATUS_UNSUPPORTED 5
#define PV_STATUS_MISSING 6
#define PV_STATUS_CHANGED 7
#define PV_STATUS_EXISTS 8
#define PV_STATUS_NOT_OPEN 9
#define PV_STATUS_PANIC 10
#define PV_STATUS_ERROR 11

typedef int32_t pv_error_kind;

#define PV_ERROR_KIND_NONE 0
#define PV_ERROR_KIND_CANCELLED 1
#define PV_ERROR_KIND_UNSUPPORTED 2
#define PV_ERROR_KIND_MISSING_FILE 3
#define PV_ERROR_KIND_MISSING_PROFILE 4
#define PV_ERROR_KIND_MISSING_RASTER 5
#define PV_ERROR_KIND_MISSING_MODEL 6
#define PV_ERROR_KIND_MISSING 7
#define PV_ERROR_KIND_CHANGED 8
#define PV_ERROR_KIND_EXISTS 9
#define PV_ERROR_KIND_INVALID 10
#define PV_ERROR_KIND_NOT_OPEN 11
#define PV_ERROR_KIND_OTHER 12
#define PV_ERROR_KIND_INVALID_ARGUMENT 13
#define PV_ERROR_KIND_INVALID_HANDLE 14
#define PV_ERROR_KIND_PANIC 15

#define PV_GPU_DEFAULT 0
#define PV_GPU_OFF 1

#define PV_EXPORT_JPEG 0
#define PV_EXPORT_TIFF 1

#define PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT 0
#define PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT 1
#define PV_RENDER_OUTPUT_DISPLAY_P3_RGB16 2

#define PV_VIEW_FIT 0
#define PV_VIEW_FULL 1
#define PV_VIEW_REGION 2

#define PV_SAMPLE_U8 0
#define PV_SAMPLE_U16 1
#define PV_SAMPLE_F16_BITS 2

#define PV_FRAME_FLAG_ON_GPU 1u

/*
 * Owned pixel buffer. `len` and `capacity` are element counts (not bytes);
 * byte length is len * (sample_format == PV_SAMPLE_U8 ? 1 : 2).
 * Rows are top-to-bottom, samples tightly packed in channels per pixel, with
 * no row padding. Layout matches #[repr(C)] on 64-bit targets (48 bytes):
 * data at 0, width 8, height 12, channels 16, sample_format 20, len 24,
 * capacity 32, flags 40, then 4 bytes trailing padding.
 * flags & PV_FRAME_FLAG_ON_GPU != 0 indicates GPU participation reported by
 * Frame::on_gpu() (pv_renderer_render) or RenderedOutput::on_gpu()
 * (pv_renderer_render_output); 0 means CPU rendering/fallback.
 *
 * On PV_STATUS_OK, the caller owns `data` and must release it once with
 * pv_frame_free(&frame). pv_frame_free reconstructs the original Rust Vec
 * (using data, len and capacity) and zeroes the struct. The same frame must
 * NEVER be copied by value and freed twice: each copy still holds the same
 * allocation pointer. In C# pass it by reference (`ref pv_frame`) to
 * pv_frame_free so the caller's struct is zeroed. Calling pv_frame_free on a
 * NULL, zeroed or misaligned (for 16-bit samples) struct returns
 * PV_STATUS_INVALID_ARGUMENT.
 */
typedef struct pv_frame {
    void *data;
    uint32_t width;
    uint32_t height;
    uint32_t channels;
    uint32_t sample_format;
    uint64_t len;
    uint64_t capacity;
    uint32_t flags;
} pv_frame;

/*
 * format: PV_EXPORT_JPEG (0) or PV_EXPORT_TIFF (1); target extension must match.
 * quality: 1..=100 (validated for both formats; applied to JPEG encoding).
 * long_edge: maximum long edge in pixels, 0 for full size (never enlarged).
 * replace: 0 refuses an existing file (PV_STATUS_EXISTS), 1 replaces it.
 * capture / develop: 0 or 1, only valid with Include::Custom (EXIF vs develop XMP).
 * Location metadata is not written. pv_export_create checks out_export first:
 * if out_export is non-NULL it is set to NULL before validating options (so a
 * NULL options or later error never leaves a stale handle in *out_export).
 */
typedef struct pv_export_options {
    int32_t format;
    uint32_t quality;
    uint32_t long_edge;
    int32_t replace;
    int32_t capture;
    int32_t develop;
} pv_export_options;

/* Version and thread-local last error. Every function is panic-contained. */
PV_API uint32_t pv_version(void);
PV_API const char *pv_status_name(int32_t status);
PV_API int32_t pv_last_error_status(void);
PV_API int32_t pv_last_error_kind(void);
/*
 * NUL-terminated UTF-8 message on the calling thread; never NULL. The pointer
 * stays valid only until the next pv_status-returning call on the same thread
 * (success clears it) or thread exit; copy it immediately into managed memory.
 * pv_last_error_message_len() returns the byte length excluding the NUL.
 */
PV_API const char *pv_last_error_message(void);
PV_API size_t pv_last_error_message_len(void);

/*
 * data_dir may be NULL or "" for no external data folder; otherwise a UTF-8
 * directory searched for camera-profiles/lens-profiles/xmp-presets.
 * gpu_mode is PV_GPU_DEFAULT (0) or PV_GPU_OFF (1).
 */
PV_API pv_status pv_context_create(const char *data_dir, int32_t gpu_mode,
                                   pv_context **out_context);
PV_API pv_status pv_context_destroy(pv_context *context);

/*
 * Cancel wraps Arc<AtomicBool>. pv_cancel_request is idempotent and thread-safe
 * and can be called repeatedly from any thread while work is running. Long
 * running functions accept a NULL cancel pointer for non-cancellable work.
 * Destroying the Cancel handle after requesting cancellation is safe: work
 * already holding the flag Arc keeps observing it.
 */
PV_API pv_status pv_cancel_create(pv_cancel **out_cancel);
PV_API pv_status pv_cancel_request(pv_cancel *cancel);
PV_API pv_status pv_cancel_is_cancelled(pv_cancel *cancel, int32_t *out_value);
PV_API pv_status pv_cancel_destroy(pv_cancel *cancel);

/*
 * Opens a photo and initializes its EditSession recipe from
 * Photo::adobe_default(). cancel may be NULL.
 */
PV_API pv_status pv_photo_open(pv_context *context, const char *path,
                               pv_cancel *cancel, pv_photo **out_photo);
PV_API pv_status pv_photo_destroy(pv_photo *photo);

/*
 * Parameter names use Parameter::named (e.g. "exposure", "temperature").
 * Set uses Gesture::Released, so each set call is one History step.
 * Undo/Redo write 1 when the history moved and 0 when there was nothing to do.
 */
PV_API pv_status pv_photo_get_parameter(pv_photo *photo, const char *name,
                                        float *out_value);
PV_API pv_status pv_photo_set_parameter(pv_photo *photo, const char *name,
                                        float value);
PV_API pv_status pv_photo_undo(pv_photo *photo, int32_t *out_changed);
PV_API pv_status pv_photo_redo(pv_photo *photo, int32_t *out_changed);
PV_API pv_status pv_photo_can_undo(pv_photo *photo, int32_t *out_value);
PV_API pv_status pv_photo_can_redo(pv_photo *photo, int32_t *out_value);

PV_API pv_status pv_image_decode_full(pv_photo *photo, pv_cancel *cancel,
                                      pv_image **out_image);
PV_API pv_status pv_image_destroy(pv_image *image);

/*
 * Renderer is NOT thread-concurrent: calls for one Renderer must be serialized
 * by the caller on one render thread/queue (concurrent calls are also
 * mutex-serialized internally as a backstop). Recipe input is a snapshot of
 * photo's EditSession recipe taken at call start.
 *
 * View arguments: PV_VIEW_FIT uses a0 = long edge (> 0); PV_VIEW_FULL ignores
 * a0..a3; PV_VIEW_REGION uses a0=x, a1=y, a2=width (>0), a3=height (>0) in full
 * output pixels. cancel may be NULL.
 *
 * pv_renderer_render returns sRGB-encoded 16-bit RGB (channels=3,
 * sample_format=PV_SAMPLE_U16; on GPU these are widened 8-bit values).
 *
 * pv_renderer_render_output calls Renderer::render_output with output_spec:
 *   PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT (0): linear scRGB, 4 channels
 *     (RGBA, alpha 1.0), IEEE half bit patterns (PV_SAMPLE_F16_BITS);
 *   PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT (1): Display P3 with sRGB transfer,
 *     4 channels (RGBA, alpha 1.0), half bit patterns (PV_SAMPLE_F16_BITS);
 *   PV_RENDER_OUTPUT_DISPLAY_P3_RGB16 (2): Display P3 with sRGB transfer, clamped
 *     to 0..1, 3 channels (RGB), unsigned 16-bit levels (PV_SAMPLE_U16).
 * All return tightly packed owned buffers via into_samples16() with zero copy.
 */
PV_API pv_status pv_renderer_create(pv_context *context,
                                    pv_renderer **out_renderer);
PV_API pv_status pv_renderer_destroy(pv_renderer *renderer);
PV_API pv_status pv_renderer_render(pv_renderer *renderer, pv_photo *photo,
                                    pv_image *image, int32_t view_kind,
                                    uint32_t a0, uint32_t a1, uint32_t a2,
                                    uint32_t a3, pv_cancel *cancel,
                                    pv_frame *out_frame);
PV_API pv_status pv_renderer_render_output(pv_renderer *renderer,
                                           pv_photo *photo, pv_image *image,
                                           int32_t view_kind, uint32_t a0,
                                           uint32_t a1, uint32_t a2, uint32_t a3,
                                           int32_t output_spec,
                                           pv_cancel *cancel,
                                           pv_frame *out_frame);

/*
 * Export settings and requests. pv_export_run is synchronous and must be called
 * from a C# background worker thread, never the UI thread. It captures the
 * photo's recipe snapshot once at start and reuses photo's held full decode (or
 * `image` via Photo::export_image when non-NULL, otherwise Photo::export).
 * out_width and out_height are optional (may be NULL).
 */
PV_API pv_status pv_export_create(const char *target_path,
                                  const pv_export_options *options,
                                  pv_export **out_export);
PV_API pv_status pv_export_destroy(pv_export *export);
PV_API pv_status pv_export_run(pv_export *export, pv_photo *photo,
                               pv_image *image_or_null, pv_cancel *cancel,
                               uint32_t *out_width, uint32_t *out_height);

PV_API pv_status pv_frame_free(pv_frame *frame);

#ifdef PVRAWDEVELOP_ENABLE_TEST_PANIC
/*
 * Exported only when built with `--features test-panic`; define
 * PVRAWDEVELOP_ENABLE_TEST_PANIC to declare it in C. Deliberately panics inside
 * Rust and returns PV_STATUS_PANIC with PV_ERROR_KIND_PANIC instead of
 * unwinding across the ABI.
 */
PV_API pv_status pv_test_panic(void);
#endif

#ifdef __cplusplus
}
#endif

#endif
