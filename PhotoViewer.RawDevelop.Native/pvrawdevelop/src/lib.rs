//! Narrow C ABI for PhotoViewer's RAW develop window over `rawmakase-core`.
//!
//! Every exported function runs its body inside `std::panic::catch_unwind` via
//! [`ffi_status`](status::ffi_status) or [`ffi_value`](status::ffi_value), so no
//! Rust panic can unwind across the C boundary. See `include/pvrawdevelop.h` and
//! `README.md` for pointer, thread, frame ownership and destroy-order contracts.

#![allow(non_camel_case_types)]

mod frame;
mod handles;
mod status;
mod text;

#[cfg(test)]
mod tests;

pub use frame::{
    PV_FRAME_FLAG_ON_GPU, PV_SAMPLE_F16_BITS, PV_SAMPLE_U8, PV_SAMPLE_U16, PV_VIEW_FIT,
    PV_VIEW_FULL, PV_VIEW_REGION, pv_frame,
};
pub use handles::{pv_cancel, pv_context, pv_export, pv_image, pv_photo, pv_renderer};
pub use status::{
    PV_ERROR_KIND_CANCELLED, PV_ERROR_KIND_CHANGED, PV_ERROR_KIND_EXISTS, PV_ERROR_KIND_INVALID,
    PV_ERROR_KIND_INVALID_ARGUMENT, PV_ERROR_KIND_INVALID_HANDLE, PV_ERROR_KIND_MISSING,
    PV_ERROR_KIND_MISSING_FILE, PV_ERROR_KIND_MISSING_MODEL, PV_ERROR_KIND_MISSING_PROFILE,
    PV_ERROR_KIND_MISSING_RASTER, PV_ERROR_KIND_NONE, PV_ERROR_KIND_NOT_OPEN, PV_ERROR_KIND_OTHER,
    PV_ERROR_KIND_PANIC, PV_ERROR_KIND_UNSUPPORTED, PV_STATUS_CANCELLED, PV_STATUS_CHANGED,
    PV_STATUS_ERROR, PV_STATUS_EXISTS, PV_STATUS_INVALID, PV_STATUS_INVALID_ARGUMENT,
    PV_STATUS_INVALID_HANDLE, PV_STATUS_MISSING, PV_STATUS_NOT_OPEN, PV_STATUS_OK, PV_STATUS_PANIC,
    PV_STATUS_UNSUPPORTED,
};
pub use text::pv_text;

use frame::{free_frame, view_from_raw};
use handles::{
    CancelInner, ContextInner, ExportFormat, ExportInner, HandleTag, ImageInner, PhotoInner,
    RendererInner, insert_handle, lock_session, lookup, opaque_ptr, remove_handle,
};
use rawmakase_core::{
    Cancel, Decode, EditSession, Existing, ExportRequest, Gesture, Include, Parameter,
    RenderOutputSpec,
};
use status::{PvFailure, PvResult, ffi_status, ffi_value, read_nonempty_string, read_string};
use std::ffi::{c_char, c_void};
use std::path::PathBuf;
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use text::{apply_info_json, free_text};

pub const PV_GPU_DEFAULT: i32 = 0;
pub const PV_GPU_OFF: i32 = 1;

pub const PV_GESTURE_HELD: i32 = 0;
pub const PV_GESTURE_RELEASED: i32 = 1;

pub const PV_EXPORT_JPEG: i32 = 0;
pub const PV_EXPORT_TIFF: i32 = 1;

pub const PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT: i32 = 0;
pub const PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT: i32 = 1;
pub const PV_RENDER_OUTPUT_DISPLAY_P3_RGB16: i32 = 2;

/// Export encoding and metadata choices. The format is explicit and the target
/// extension must match it (`.jpg`/`.jpeg` or `.tif`/`.tiff`). `long_edge == 0`
/// exports at full size. `replace`, `capture` and `develop` take 0 or 1.
#[repr(C)]
pub struct pv_export_options {
    pub format: i32,
    pub quality: u32,
    pub long_edge: u32,
    pub replace: i32,
    pub capture: i32,
    pub develop: i32,
}

fn cancel_flag(cancel: *mut pv_cancel) -> PvResult<Option<Arc<AtomicBool>>> {
    if cancel.is_null() {
        return Ok(None);
    }
    let inner = lookup::<CancelInner>(opaque_ptr(cancel), HandleTag::Cancel)?;
    Ok(Some(Arc::clone(&inner.flag)))
}

fn core_cancel<'a>(flag: &'a Option<Arc<AtomicBool>>) -> Cancel<'a> {
    match flag {
        Some(arc) => Cancel::new(arc.as_ref()),
        None => Cancel::NEVER,
    }
}

fn precheck_cancel(flag: &Option<Arc<AtomicBool>>) -> PvResult<()> {
    if flag.as_ref().is_some_and(|f| f.load(Ordering::Relaxed)) {
        return Err(PvFailure::cancelled("Operation cancelled"));
    }
    Ok(())
}

fn write_out_handle<T>(out: *mut *mut T, handle: *mut c_void) {
    unsafe { out.write(handle.cast::<T>()) };
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_version() -> u32 {
    ffi_value(0, || 1)
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_status_name(status: i32) -> *const c_char {
    ffi_value(c"unknown".as_ptr(), || status::status_name(status).as_ptr())
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_last_error_status() -> i32 {
    ffi_value(PV_STATUS_ERROR, status::last_error_status)
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_last_error_kind() -> i32 {
    ffi_value(PV_ERROR_KIND_OTHER, status::last_error_kind)
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_last_error_message() -> *const c_char {
    ffi_value(
        c"last error message unavailable".as_ptr(),
        status::last_error_message_ptr,
    )
}

#[unsafe(no_mangle)]
pub extern "C" fn pv_last_error_message_len() -> usize {
    ffi_value(0, status::last_error_message_len)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_context_create(
    data_dir: *const c_char,
    gpu_mode: i32,
    out_context: *mut *mut pv_context,
) -> i32 {
    ffi_status(|| {
        if out_context.is_null() {
            return Err(PvFailure::invalid_argument("out_context is null"));
        }
        write_out_handle(out_context, ptr::null_mut());
        let mut builder = rawmakase_core::Context::builder();
        if !data_dir.is_null() {
            let dir = unsafe { read_string(data_dir, "data_dir")? };
            if !dir.is_empty() {
                builder = builder.data_dirs([PathBuf::from(dir)]);
            }
        }
        match gpu_mode {
            PV_GPU_DEFAULT => {}
            PV_GPU_OFF => {
                #[cfg(any(target_os = "macos", target_os = "windows"))]
                {
                    builder = builder.gpu(rawmakase_core::Gpu::Off);
                }
            }
            other => {
                return Err(PvFailure::invalid_argument(format!(
                    "gpu_mode must be 0 (default) or 1 (off), got {other}"
                )));
            }
        }
        let context = builder.build().map_err(PvFailure::from)?;
        let handle = insert_handle(HandleTag::Context, ContextInner { context });
        write_out_handle(out_context, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_context_destroy(context: *mut pv_context) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(context), HandleTag::Context))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_cancel_create(out_cancel: *mut *mut pv_cancel) -> i32 {
    ffi_status(|| {
        if out_cancel.is_null() {
            return Err(PvFailure::invalid_argument("out_cancel is null"));
        }
        write_out_handle(out_cancel, ptr::null_mut());
        let handle = insert_handle(
            HandleTag::Cancel,
            CancelInner {
                flag: Arc::new(AtomicBool::new(false)),
            },
        );
        write_out_handle(out_cancel, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_cancel_request(cancel: *mut pv_cancel) -> i32 {
    ffi_status(|| {
        let inner = lookup::<CancelInner>(opaque_ptr(cancel), HandleTag::Cancel)?;
        inner.flag.store(true, Ordering::Relaxed);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_cancel_reset(cancel: *mut pv_cancel) -> i32 {
    ffi_status(|| {
        let inner = lookup::<CancelInner>(opaque_ptr(cancel), HandleTag::Cancel)?;
        inner.flag.store(false, Ordering::Relaxed);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_cancel_is_cancelled(
    cancel: *mut pv_cancel,
    out_value: *mut i32,
) -> i32 {
    ffi_status(|| {
        if out_value.is_null() {
            return Err(PvFailure::invalid_argument("out_value is null"));
        }
        let inner = lookup::<CancelInner>(opaque_ptr(cancel), HandleTag::Cancel)?;
        unsafe { out_value.write(i32::from(inner.flag.load(Ordering::Relaxed))) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_cancel_destroy(cancel: *mut pv_cancel) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(cancel), HandleTag::Cancel))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_open(
    context: *mut pv_context,
    path: *const c_char,
    cancel: *mut pv_cancel,
    out_photo: *mut *mut pv_photo,
) -> i32 {
    ffi_status(|| {
        if out_photo.is_null() {
            return Err(PvFailure::invalid_argument("out_photo is null"));
        }
        write_out_handle(out_photo, ptr::null_mut());
        let ctx = lookup::<ContextInner>(opaque_ptr(context), HandleTag::Context)?;
        let path_string = unsafe { read_nonempty_string(path, "path")? };
        let flag = cancel_flag(cancel)?;
        precheck_cancel(&flag)?;
        let photo = ctx
            .context
            .open(PathBuf::from(path_string), core_cancel(&flag))
            .map_err(PvFailure::from)?;
        let recipe = photo.adobe_default().map_err(PvFailure::from)?;
        let handle = insert_handle(
            HandleTag::Photo,
            PhotoInner {
                context: ctx.context.clone(),
                photo,
                session: Mutex::new(EditSession::new(recipe)),
            },
        );
        write_out_handle(out_photo, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_destroy(photo: *mut pv_photo) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(photo), HandleTag::Photo))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_get_parameter(
    photo: *mut pv_photo,
    name: *const c_char,
    out_value: *mut f32,
) -> i32 {
    ffi_status(|| {
        if out_value.is_null() {
            return Err(PvFailure::invalid_argument("out_value is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let name_str = unsafe { read_nonempty_string(name, "name")? };
        let parameter = Parameter::named(&name_str).ok_or_else(|| {
            PvFailure::invalid_argument(format!("unknown parameter name '{name_str}'"))
        })?;
        let session = lock_session(&inner.session);
        let value = inner.photo.value(session.recipe(), parameter);
        unsafe { out_value.write(value) };
        Ok(())
    })
}

unsafe fn set_parameter_with_gesture(
    photo: *mut pv_photo,
    name: *const c_char,
    value: f32,
    gesture: Gesture,
) -> PvResult<()> {
    let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
    let name_str = unsafe { read_nonempty_string(name, "name")? };
    let parameter = Parameter::named(&name_str).ok_or_else(|| {
        PvFailure::invalid_argument(format!("unknown parameter name '{name_str}'"))
    })?;
    let mut session = lock_session(&inner.session);
    session
        .edit(gesture, |recipe| inner.photo.set(recipe, parameter, value))
        .map_err(PvFailure::from)
}

fn gesture_from_raw(gesture: i32) -> PvResult<Gesture> {
    match gesture {
        PV_GESTURE_HELD => Ok(Gesture::Held),
        PV_GESTURE_RELEASED => Ok(Gesture::Released),
        other => Err(PvFailure::invalid_argument(format!(
            "gesture must be 0 (Held) or 1 (Released), got {other}"
        ))),
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_set_parameter(
    photo: *mut pv_photo,
    name: *const c_char,
    value: f32,
) -> i32 {
    ffi_status(|| unsafe { set_parameter_with_gesture(photo, name, value, Gesture::Released) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_set_parameter_gesture(
    photo: *mut pv_photo,
    name: *const c_char,
    value: f32,
    gesture: i32,
) -> i32 {
    ffi_status(|| {
        let gesture = gesture_from_raw(gesture)?;
        unsafe { set_parameter_with_gesture(photo, name, value, gesture) }
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_release_gesture(photo: *mut pv_photo) -> i32 {
    ffi_status(|| {
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        lock_session(&inner.session).release();
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_uses_ai_denoise(
    photo: *mut pv_photo,
    out_value: *mut i32,
) -> i32 {
    ffi_status(|| {
        if out_value.is_null() {
            return Err(PvFailure::invalid_argument("out_value is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let uses = lock_session(&inner.session).recipe().uses_ai_denoise();
        unsafe { out_value.write(i32::from(uses)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_undo(photo: *mut pv_photo, out_changed: *mut i32) -> i32 {
    ffi_status(|| {
        if out_changed.is_null() {
            return Err(PvFailure::invalid_argument("out_changed is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let changed = lock_session(&inner.session).undo();
        unsafe { out_changed.write(i32::from(changed)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_redo(photo: *mut pv_photo, out_changed: *mut i32) -> i32 {
    ffi_status(|| {
        if out_changed.is_null() {
            return Err(PvFailure::invalid_argument("out_changed is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let changed = lock_session(&inner.session).redo();
        unsafe { out_changed.write(i32::from(changed)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_can_undo(photo: *mut pv_photo, out_value: *mut i32) -> i32 {
    ffi_status(|| {
        if out_value.is_null() {
            return Err(PvFailure::invalid_argument("out_value is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let can = lock_session(&inner.session).can_undo();
        unsafe { out_value.write(i32::from(can)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_can_redo(photo: *mut pv_photo, out_value: *mut i32) -> i32 {
    ffi_status(|| {
        if out_value.is_null() {
            return Err(PvFailure::invalid_argument("out_value is null"));
        }
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let can = lock_session(&inner.session).can_redo();
        unsafe { out_value.write(i32::from(can)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_image_decode_full(
    photo: *mut pv_photo,
    cancel: *mut pv_cancel,
    out_image: *mut *mut pv_image,
) -> i32 {
    ffi_status(|| {
        if out_image.is_null() {
            return Err(PvFailure::invalid_argument("out_image is null"));
        }
        write_out_handle(out_image, ptr::null_mut());
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let flag = cancel_flag(cancel)?;
        precheck_cancel(&flag)?;
        let image = inner
            .photo
            .decode(Decode::Full, core_cancel(&flag))
            .map_err(PvFailure::from)?;
        let handle = insert_handle(HandleTag::Image, ImageInner { image });
        write_out_handle(out_image, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_image_destroy(image: *mut pv_image) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(image), HandleTag::Image))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_image_stats(
    image: *mut pv_image,
    out_width: *mut u32,
    out_height: *mut u32,
) -> i32 {
    ffi_status(|| {
        if out_width.is_null() || out_height.is_null() {
            return Err(PvFailure::invalid_argument(
                "out_width and out_height must be non-null",
            ));
        }
        let inner = lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?;
        let stats = inner.image.stats();
        unsafe {
            out_width.write(stats.width);
            out_height.write(stats.height);
        }
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_renderer_create(
    context: *mut pv_context,
    out_renderer: *mut *mut pv_renderer,
) -> i32 {
    ffi_status(|| {
        if out_renderer.is_null() {
            return Err(PvFailure::invalid_argument("out_renderer is null"));
        }
        write_out_handle(out_renderer, ptr::null_mut());
        let ctx = lookup::<ContextInner>(opaque_ptr(context), HandleTag::Context)?;
        let renderer = ctx.context.renderer();
        let handle = insert_handle(
            HandleTag::Renderer,
            RendererInner {
                renderer: Mutex::new(renderer),
            },
        );
        write_out_handle(out_renderer, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_renderer_destroy(renderer: *mut pv_renderer) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(renderer), HandleTag::Renderer))
}

#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn pv_renderer_render(
    renderer: *mut pv_renderer,
    photo: *mut pv_photo,
    image: *mut pv_image,
    view_kind: i32,
    a0: u32,
    a1: u32,
    a2: u32,
    a3: u32,
    cancel: *mut pv_cancel,
    out_frame: *mut pv_frame,
) -> i32 {
    ffi_status(|| {
        if out_frame.is_null() {
            return Err(PvFailure::invalid_argument("out_frame is null"));
        }
        unsafe { out_frame.write(pv_frame::empty()) };
        let r = lookup::<RendererInner>(opaque_ptr(renderer), HandleTag::Renderer)?;
        let p = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let img = lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?;
        let view = view_from_raw(view_kind, a0, a1, a2, a3)?;
        let flag = cancel_flag(cancel)?;
        precheck_cancel(&flag)?;
        let recipe = p.snapshot_recipe();
        let frame = {
            let mut renderer = lock_session(&r.renderer);
            renderer
                .render(&img.image, &recipe, view, core_cancel(&flag))
                .map_err(PvFailure::from)?
        };
        let (width, height) = (frame.width(), frame.height());
        let flags = if frame.on_gpu() {
            PV_FRAME_FLAG_ON_GPU
        } else {
            0
        };
        let pixels = frame.rgb16();
        let owned = pv_frame::from_u16(pixels, width, height, 3, PV_SAMPLE_U16, flags)?;
        unsafe { out_frame.write(owned) };
        Ok(())
    })
}

fn output_spec_from_raw(output_spec: i32) -> PvResult<(RenderOutputSpec, u32)> {
    match output_spec {
        PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT => {
            Ok((RenderOutputSpec::LinearScRgbRgba16Float, PV_SAMPLE_F16_BITS))
        }
        PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT => {
            Ok((RenderOutputSpec::DisplayP3Rgba16Float, PV_SAMPLE_F16_BITS))
        }
        PV_RENDER_OUTPUT_DISPLAY_P3_RGB16 => Ok((RenderOutputSpec::DisplayP3Rgb16, PV_SAMPLE_U16)),
        other => Err(PvFailure::invalid_argument(format!(
            "unknown output_spec {other}; expected 0, 1 or 2"
        ))),
    }
}

fn render_output_frame(
    r: &RendererInner,
    img: &ImageInner,
    recipe: &rawmakase_core::Recipe,
    view: rawmakase_core::View,
    spec: RenderOutputSpec,
    sample_format: u32,
    flag: &Option<Arc<AtomicBool>>,
) -> PvResult<pv_frame> {
    precheck_cancel(flag)?;
    let output = {
        let mut renderer = lock_session(&r.renderer);
        renderer
            .render_output(&img.image, recipe, view, spec, core_cancel(flag))
            .map_err(PvFailure::from)?
    };
    let (width, height) = (output.width(), output.height());
    let channels = u32::try_from(output.channels())
        .map_err(|_| PvFailure::invalid_argument("render_output channels do not fit u32"))?;
    let flags = if output.on_gpu() {
        PV_FRAME_FLAG_ON_GPU
    } else {
        0
    };
    pv_frame::from_u16(
        output.into_samples16(),
        width,
        height,
        channels,
        sample_format,
        flags,
    )
}

#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn pv_renderer_render_output(
    renderer: *mut pv_renderer,
    photo: *mut pv_photo,
    image: *mut pv_image,
    view_kind: i32,
    a0: u32,
    a1: u32,
    a2: u32,
    a3: u32,
    output_spec: i32,
    cancel: *mut pv_cancel,
    out_frame: *mut pv_frame,
) -> i32 {
    ffi_status(|| {
        if out_frame.is_null() {
            return Err(PvFailure::invalid_argument("out_frame is null"));
        }
        unsafe { out_frame.write(pv_frame::empty()) };
        let r = lookup::<RendererInner>(opaque_ptr(renderer), HandleTag::Renderer)?;
        let p = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let img = lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?;
        let view = view_from_raw(view_kind, a0, a1, a2, a3)?;
        let (spec, sample_format) = output_spec_from_raw(output_spec)?;
        let flag = cancel_flag(cancel)?;
        let recipe = p.snapshot_recipe();
        let owned = render_output_frame(&r, &img, &recipe, view, spec, sample_format, &flag)?;
        unsafe { out_frame.write(owned) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn pv_renderer_render_output_recipe_json(
    renderer: *mut pv_renderer,
    photo: *mut pv_photo,
    image: *mut pv_image,
    recipe_json: *const c_char,
    view_kind: i32,
    a0: u32,
    a1: u32,
    a2: u32,
    a3: u32,
    output_spec: i32,
    cancel: *mut pv_cancel,
    out_frame: *mut pv_frame,
) -> i32 {
    ffi_status(|| {
        if out_frame.is_null() {
            return Err(PvFailure::invalid_argument("out_frame is null"));
        }
        unsafe { out_frame.write(pv_frame::empty()) };
        let r = lookup::<RendererInner>(opaque_ptr(renderer), HandleTag::Renderer)?;
        lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let img = lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?;
        let json = unsafe { read_nonempty_string(recipe_json, "recipe_json")? };
        let recipe = rawmakase_core::Recipe::from_json(&json).map_err(PvFailure::from)?;
        let view = view_from_raw(view_kind, a0, a1, a2, a3)?;
        let (spec, sample_format) = output_spec_from_raw(output_spec)?;
        let flag = cancel_flag(cancel)?;
        let owned = render_output_frame(&r, &img, &recipe, view, spec, sample_format, &flag)?;
        unsafe { out_frame.write(owned) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_export_create(
    target_path: *const c_char,
    options: *const pv_export_options,
    out_export: *mut *mut pv_export,
) -> i32 {
    ffi_status(|| {
        if out_export.is_null() {
            return Err(PvFailure::invalid_argument("out_export is null"));
        }
        write_out_handle(out_export, ptr::null_mut());
        if options.is_null() {
            return Err(PvFailure::invalid_argument("options is null"));
        }
        let opts = unsafe { options.read() };
        let format = ExportFormat::from_raw(opts.format)?;
        if !(1..=100).contains(&opts.quality) {
            return Err(PvFailure::invalid_argument(format!(
                "quality must be between 1 and 100, got {}",
                opts.quality
            )));
        }
        let replace = status::flag_set(opts.replace, "replace")?;
        let capture = status::flag_set(opts.capture, "capture")?;
        let develop = status::flag_set(opts.develop, "develop")?;
        let target_string = unsafe { read_nonempty_string(target_path, "target_path")? };
        let target = PathBuf::from(target_string);
        if !format.matches_extension(&target) {
            return Err(PvFailure::invalid_argument(
                "target extension must match export format (.jpg/.jpeg or .tif/.tiff)",
            ));
        }
        let mut settings = rawmakase_core::ExportSettings::default();
        settings.quality = opts.quality as u8;
        settings.long_edge = if opts.long_edge == 0 {
            None
        } else {
            Some(opts.long_edge)
        };
        settings.include = Include::Custom;
        settings.capture = capture;
        settings.develop = develop;
        settings.location = false;
        let mut request = ExportRequest::new(target);
        request.settings = settings;
        request.existing = if replace {
            Existing::Replace
        } else {
            Existing::Refuse
        };
        let handle = insert_handle(HandleTag::Export, ExportInner { request });
        write_out_handle(out_export, handle);
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_export_destroy(export: *mut pv_export) -> i32 {
    ffi_status(|| remove_handle(opaque_ptr(export), HandleTag::Export))
}

unsafe fn run_export_with_recipe(
    exp: &ExportInner,
    photo: &PhotoInner,
    img: Option<&ImageInner>,
    recipe: &rawmakase_core::Recipe,
    flag: &Option<Arc<AtomicBool>>,
    out_width: *mut u32,
    out_height: *mut u32,
) -> PvResult<()> {
    precheck_cancel(flag)?;
    let exported = match img {
        Some(image) => photo.photo.export_image(
            &image.image,
            recipe,
            &exp.request,
            core_cancel(flag),
            |_| {},
        ),
        None => photo
            .photo
            .export(recipe, &exp.request, core_cancel(flag), |_| {}),
    }
    .map_err(PvFailure::from)?;
    if !out_width.is_null() {
        unsafe { out_width.write(exported.width) };
    }
    if !out_height.is_null() {
        unsafe { out_height.write(exported.height) };
    }
    Ok(())
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_export_run(
    export: *mut pv_export,
    photo: *mut pv_photo,
    image: *mut pv_image,
    cancel: *mut pv_cancel,
    out_width: *mut u32,
    out_height: *mut u32,
) -> i32 {
    ffi_status(|| {
        let exp = lookup::<ExportInner>(opaque_ptr(export), HandleTag::Export)?;
        let p = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let img = if image.is_null() {
            None
        } else {
            Some(lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?)
        };
        let flag = cancel_flag(cancel)?;
        let recipe = p.snapshot_recipe();
        unsafe {
            run_export_with_recipe(
                &exp,
                &p,
                img.as_deref(),
                &recipe,
                &flag,
                out_width,
                out_height,
            )
        }
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_export_run_recipe_json(
    export: *mut pv_export,
    photo: *mut pv_photo,
    image: *mut pv_image,
    recipe_json: *const c_char,
    cancel: *mut pv_cancel,
    out_width: *mut u32,
    out_height: *mut u32,
) -> i32 {
    ffi_status(|| {
        let exp = lookup::<ExportInner>(opaque_ptr(export), HandleTag::Export)?;
        let p = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let img = if image.is_null() {
            None
        } else {
            Some(lookup::<ImageInner>(opaque_ptr(image), HandleTag::Image)?)
        };
        let json = unsafe { read_nonempty_string(recipe_json, "recipe_json")? };
        let recipe = rawmakase_core::Recipe::from_json(&json).map_err(PvFailure::from)?;
        let flag = cancel_flag(cancel)?;
        unsafe {
            run_export_with_recipe(
                &exp,
                &p,
                img.as_deref(),
                &recipe,
                &flag,
                out_width,
                out_height,
            )
        }
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_apply_xmp(
    photo: *mut pv_photo,
    path: *const c_char,
    text: *const c_char,
    lenient: i32,
    out_info: *mut pv_text,
) -> i32 {
    ffi_status(|| {
        if out_info.is_null() {
            return Err(PvFailure::invalid_argument("out_info is null"));
        }
        unsafe { out_info.write(pv_text::empty()) };
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let lenient = status::flag_set(lenient, "lenient")?;
        let xml = unsafe { read_string(text, "text")? };
        let path_buf = if path.is_null() {
            inner.photo.path().to_path_buf()
        } else {
            PathBuf::from(unsafe { read_nonempty_string(path, "path")? })
        };
        let preset = inner
            .context
            .photo_settings_from_str(&path_buf, &xml)
            .map_err(PvFailure::from)?;
        let base = inner.photo.adobe_default().map_err(PvFailure::from)?;
        let applied = if lenient {
            inner.photo.apply_settings_lenient(&base, &preset, None)
        } else {
            inner.photo.apply_settings(&base, &preset, None)
        }
        .map_err(PvFailure::from)?;
        let json = apply_info_json(&applied);
        *lock_session(&inner.session) = EditSession::new(applied.recipe);
        unsafe { out_info.write(pv_text::from_string(json)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_recipe_json(photo: *mut pv_photo, out_text: *mut pv_text) -> i32 {
    ffi_status(|| {
        if out_text.is_null() {
            return Err(PvFailure::invalid_argument("out_text is null"));
        }
        unsafe { out_text.write(pv_text::empty()) };
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let recipe = inner.snapshot_recipe();
        unsafe { out_text.write(pv_text::from_string(recipe.to_json())) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_photo_xmp_packet(photo: *mut pv_photo, out_text: *mut pv_text) -> i32 {
    ffi_status(|| {
        if out_text.is_null() {
            return Err(PvFailure::invalid_argument("out_text is null"));
        }
        unsafe { out_text.write(pv_text::empty()) };
        let inner = lookup::<PhotoInner>(opaque_ptr(photo), HandleTag::Photo)?;
        let recipe = inner.snapshot_recipe();
        let packet = inner.photo.xmp_packet(&recipe);
        unsafe { out_text.write(pv_text::from_string(packet)) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_text_free(text: *mut pv_text) -> i32 {
    ffi_status(|| unsafe { free_text(text) })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pv_frame_free(frame: *mut pv_frame) -> i32 {
    ffi_status(|| unsafe { free_frame(frame) })
}

#[cfg(feature = "test-panic")]
#[unsafe(no_mangle)]
pub extern "C" fn pv_test_panic() -> i32 {
    ffi_status(|| -> PvResult {
        panic!("pv_test_panic requested");
    })
}
