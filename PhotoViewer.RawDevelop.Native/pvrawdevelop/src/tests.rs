use super::*;
use std::ffi::{CStr, CString};
#[cfg(feature = "test-panic")]
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::{Path, PathBuf};

fn cstr(text: &str) -> CString {
    CString::new(text).unwrap()
}

fn last_error_text() -> String {
    let ptr = pv_last_error_message();
    assert!(!ptr.is_null());
    unsafe { CStr::from_ptr(ptr) }.to_str().unwrap().to_owned()
}

fn make_context(gpu_mode: i32) -> *mut pv_context {
    let mut ctx = ptr::null_mut();
    let status = unsafe { pv_context_create(ptr::null(), gpu_mode, &mut ctx) };
    assert_eq!(status, PV_STATUS_OK, "{}", last_error_text());
    assert!(!ctx.is_null());
    ctx
}

fn write_test_png(dir: &Path) -> PathBuf {
    let mut image = image::RgbImage::new(64, 48);
    for (x, y, pixel) in image.enumerate_pixels_mut() {
        *pixel = image::Rgb([(x * 3) as u8, (y * 4) as u8, ((x + y) * 2) as u8]);
    }
    let path = dir.join("sample.png");
    image.save(&path).unwrap();
    path
}

#[test]
fn frame_c_layout_matches_header_offsets() {
    #[cfg(target_pointer_width = "64")]
    {
        use std::mem::{offset_of, size_of};
        assert_eq!(size_of::<pv_frame>(), 48);
        assert_eq!(offset_of!(pv_frame, data), 0);
        assert_eq!(offset_of!(pv_frame, width), 8);
        assert_eq!(offset_of!(pv_frame, height), 12);
        assert_eq!(offset_of!(pv_frame, channels), 16);
        assert_eq!(offset_of!(pv_frame, sample_format), 20);
        assert_eq!(offset_of!(pv_frame, len), 24);
        assert_eq!(offset_of!(pv_frame, capacity), 32);
        assert_eq!(offset_of!(pv_frame, flags), 40);
        assert_eq!(size_of::<pv_export_options>(), 24);
    }
}

#[test]
fn null_and_invalid_handles_are_rejected_without_unwinding() {
    unsafe {
        let mut out = 1usize as *mut pv_context;
        assert_eq!(
            pv_context_create(ptr::null(), PV_GPU_OFF, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_context_create(ptr::null(), PV_GPU_OFF, &mut out),
            PV_STATUS_OK
        );
        assert!(!out.is_null());

        assert_eq!(
            pv_context_destroy(ptr::null_mut()),
            PV_STATUS_INVALID_HANDLE
        );
        let forged = 0xdead_beefusize as *mut pv_photo;
        assert_eq!(pv_photo_destroy(forged), PV_STATUS_INVALID_HANDLE);
        assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_INVALID_HANDLE);

        let as_context = out.cast::<pv_context>();
        assert_eq!(pv_context_destroy(as_context), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(as_context), PV_STATUS_INVALID_HANDLE);

        let real_ctx = make_context(PV_GPU_OFF);
        assert_eq!(
            pv_photo_destroy(real_ctx.cast::<pv_photo>()),
            PV_STATUS_INVALID_HANDLE
        );
        let mut renderer = ptr::null_mut();
        assert_eq!(pv_renderer_create(real_ctx, &mut renderer), PV_STATUS_OK);
        assert_eq!(pv_renderer_destroy(renderer), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(real_ctx), PV_STATUS_OK);

        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, ptr::null(), ptr::null_mut(), &mut photo),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(photo.is_null());

        let bad_utf8 = [0xffu8, 0u8];
        assert_eq!(
            pv_photo_open(
                ctx,
                bad_utf8.as_ptr().cast::<c_char>(),
                ptr::null_mut(),
                &mut photo,
            ),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_INVALID_ARGUMENT);
        assert!(!last_error_text().is_empty());

        let mut dummy_ctx = ptr::null_mut();
        assert_eq!(
            pv_context_create(c"dir".as_ptr(), 99, &mut dummy_ctx),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn frame_rejects_null_overflow_and_double_free() {
    unsafe {
        assert_eq!(pv_frame_free(ptr::null_mut()), PV_STATUS_INVALID_ARGUMENT);

        let mut overflow = pv_frame {
            data: 8usize as *mut c_void,
            width: u32::MAX,
            height: u32::MAX,
            channels: u32::MAX,
            sample_format: PV_SAMPLE_U16,
            len: u64::MAX,
            capacity: u64::MAX,
            flags: 0,
        };
        assert_eq!(pv_frame_free(&mut overflow), PV_STATUS_INVALID_ARGUMENT);

        let mut mismatch = pv_frame {
            data: 8usize as *mut c_void,
            width: 10,
            height: 10,
            channels: 3,
            sample_format: PV_SAMPLE_U16,
            len: 100,
            capacity: 100,
            flags: PV_FRAME_FLAG_ON_GPU,
        };
        assert_eq!(pv_frame_free(&mut mismatch), PV_STATUS_INVALID_ARGUMENT);

        for sample_format in [PV_SAMPLE_U16, PV_SAMPLE_F16_BITS] {
            let mut misaligned = pv_frame {
                data: 3usize as *mut c_void,
                width: 1,
                height: 1,
                channels: 1,
                sample_format,
                len: 1,
                capacity: 1,
                flags: 0,
            };
            assert_eq!(pv_frame_free(&mut misaligned), PV_STATUS_INVALID_ARGUMENT);
            assert_eq!(misaligned.data as usize, 3);
        }

        let mut owned = pv_frame::from_u16(
            vec![1, 2, 3, 4],
            1,
            1,
            4,
            PV_SAMPLE_U16,
            PV_FRAME_FLAG_ON_GPU,
        )
        .unwrap();
        assert_eq!(owned.flags, PV_FRAME_FLAG_ON_GPU);
        assert_eq!(pv_frame_free(&mut owned), PV_STATUS_OK);
        assert!(owned.data.is_null());
        assert_eq!(owned.len, 0);
        assert_eq!(owned.flags, 0);
        assert_eq!(pv_frame_free(&mut owned), PV_STATUS_INVALID_ARGUMENT);
    }
}

#[test]
fn panics_are_caught_and_reported_on_last_error() {
    let status = ffi_status(|| -> PvResult {
        panic!("internal deliberate panic");
    });
    assert_eq!(status, PV_STATUS_PANIC);
    assert_eq!(pv_last_error_status(), PV_STATUS_PANIC);
    assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_PANIC);
    assert!(last_error_text().contains("internal deliberate panic"));

    #[cfg(feature = "test-panic")]
    {
        let outcome = catch_unwind(AssertUnwindSafe(|| pv_test_panic()));
        assert_eq!(outcome.unwrap(), PV_STATUS_PANIC);
        assert_eq!(pv_last_error_status(), PV_STATUS_PANIC);
        assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_PANIC);
        assert!(last_error_text().contains("pv_test_panic requested"));
    }

    let mut cancel = ptr::null_mut();
    assert_eq!(unsafe { pv_cancel_create(&mut cancel) }, PV_STATUS_OK);
    assert_eq!(pv_last_error_status(), PV_STATUS_OK);
    assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_NONE);
    assert_eq!(last_error_text(), "");
    assert_eq!(unsafe { pv_cancel_destroy(cancel) }, PV_STATUS_OK);
    assert_eq!(pv_version(), 1);
    let name = unsafe { CStr::from_ptr(pv_status_name(PV_STATUS_PANIC)) }
        .to_str()
        .unwrap();
    assert_eq!(name, "panic");
}

#[test]
fn cancel_is_repeatable_and_propagates_into_core_calls() {
    unsafe {
        let mut cancel = ptr::null_mut();
        assert_eq!(pv_cancel_create(&mut cancel), PV_STATUS_OK);
        let mut state = -1;
        assert_eq!(pv_cancel_is_cancelled(cancel, &mut state), PV_STATUS_OK);
        assert_eq!(state, 0);
        assert_eq!(pv_cancel_request(cancel), PV_STATUS_OK);
        assert_eq!(pv_cancel_request(cancel), PV_STATUS_OK);
        assert_eq!(pv_cancel_is_cancelled(cancel, &mut state), PV_STATUS_OK);
        assert_eq!(state, 1);
        assert_eq!(
            pv_cancel_is_cancelled(cancel, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );

        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        let missing = c"/nonexistent/pvrawdevelop-test-photo.raw".as_ptr();
        assert_eq!(
            pv_photo_open(ctx, missing, cancel, &mut photo),
            PV_STATUS_CANCELLED
        );
        assert_eq!(pv_last_error_kind(), PV_ERROR_KIND_CANCELLED);
        assert!(photo.is_null());

        let dir = tempfile::tempdir().unwrap();
        let png = write_test_png(dir.path());
        let path = cstr(png.to_str().unwrap());
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, cancel, &mut image),
            PV_STATUS_CANCELLED
        );
        assert!(image.is_null());

        assert_eq!(pv_cancel_destroy(cancel), PV_STATUS_OK);
        assert_eq!(pv_cancel_request(cancel), PV_STATUS_INVALID_HANDLE);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn export_settings_are_validated_and_unknown_parameter_rejected() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let jpg_path = cstr(dir.path().join("out.jpg").to_str().unwrap());
        let tiff_path = cstr(dir.path().join("out.tiff").to_str().unwrap());
        let mut export = ptr::null_mut();

        let bad_quality = pv_export_options {
            format: PV_EXPORT_JPEG,
            quality: 0,
            long_edge: 0,
            replace: 0,
            capture: 1,
            develop: 1,
        };
        assert_eq!(
            pv_export_create(jpg_path.as_ptr(), &bad_quality, &mut export),
            PV_STATUS_INVALID_ARGUMENT
        );
        let bad_flag = pv_export_options {
            format: PV_EXPORT_JPEG,
            quality: 90,
            long_edge: 0,
            replace: 2,
            capture: 1,
            develop: 1,
        };
        assert_eq!(
            pv_export_create(jpg_path.as_ptr(), &bad_flag, &mut export),
            PV_STATUS_INVALID_ARGUMENT
        );
        let bad_ext = pv_export_options {
            format: PV_EXPORT_TIFF,
            quality: 90,
            long_edge: 0,
            replace: 0,
            capture: 1,
            develop: 1,
        };
        assert_eq!(
            pv_export_create(jpg_path.as_ptr(), &bad_ext, &mut export),
            PV_STATUS_INVALID_ARGUMENT
        );
        let mut sentinel_export = 0x1234usize as *mut pv_export;
        assert_eq!(
            pv_export_create(tiff_path.as_ptr(), ptr::null(), &mut sentinel_export),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(sentinel_export.is_null());
        assert_eq!(
            pv_export_create(tiff_path.as_ptr(), ptr::null(), ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_export_create(ptr::null(), &bad_quality, &mut sentinel_export),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(sentinel_export.is_null());

        let ctx = make_context(PV_GPU_OFF);
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!(
            pv_photo_set_parameter(photo, c"not_a_parameter".as_ptr(), 1.0),
            PV_STATUS_INVALID_ARGUMENT
        );
        let mut value = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value),
            PV_STATUS_OK
        );

        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn photo_edit_render_and_export_work_end_to_end_and_free_cleanly() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());

        let mut cancel = ptr::null_mut();
        assert_eq!(pv_cancel_create(&mut cancel), PV_STATUS_OK);

        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );

        let mut initial = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut initial),
            PV_STATUS_OK
        );
        let mut can_undo = 0;
        assert_eq!(pv_photo_can_undo(photo, &mut can_undo), PV_STATUS_OK);
        assert_eq!(can_undo, 0);

        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), initial + 0.25),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), initial + 0.5),
            PV_STATUS_OK
        );
        let mut value = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value),
            PV_STATUS_OK
        );
        assert!((value - (initial + 0.5)).abs() < 1e-4);

        let mut changed = 0;
        assert_eq!(pv_photo_undo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value);
        assert!((value - (initial + 0.25)).abs() < 1e-4);
        let mut can_redo = 0;
        assert_eq!(pv_photo_can_redo(photo, &mut can_redo), PV_STATUS_OK);
        assert_eq!(can_redo, 1);
        assert_eq!(pv_photo_redo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);

        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, cancel, &mut image),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        let mut renderer = ptr::null_mut();
        assert_eq!(pv_renderer_create(ctx, &mut renderer), PV_STATUS_OK);

        let mut frame = pv_frame::empty();
        assert_eq!(
            pv_renderer_render(
                renderer,
                photo,
                image,
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                cancel,
                &mut frame,
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert!(frame.width > 0 && frame.height > 0);
        assert!(frame.width <= 32 && frame.height <= 32);
        assert_eq!(frame.channels, 3);
        assert_eq!(frame.sample_format, PV_SAMPLE_U16);
        assert_eq!(frame.flags & PV_FRAME_FLAG_ON_GPU, 0);
        assert_eq!(frame.len, u64::from(frame.width * frame.height * 3));
        assert!(!frame.data.is_null());
        assert_eq!(pv_frame_free(&mut frame), PV_STATUS_OK);

        assert_eq!(
            pv_renderer_render(
                renderer,
                photo,
                image,
                PV_VIEW_REGION,
                2,
                3,
                10,
                11,
                cancel,
                &mut frame,
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!((frame.width, frame.height), (10, 11));
        assert_eq!(pv_frame_free(&mut frame), PV_STATUS_OK);

        assert_eq!(
            pv_renderer_render(
                renderer,
                photo,
                image,
                PV_VIEW_FIT,
                0,
                0,
                0,
                0,
                cancel,
                &mut frame,
            ),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(frame.data.is_null());

        for (spec, channels, format) in [
            (
                PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT,
                4u32,
                PV_SAMPLE_F16_BITS,
            ),
            (
                PV_RENDER_OUTPUT_DISPLAY_P3_RGBA16_FLOAT,
                4u32,
                PV_SAMPLE_F16_BITS,
            ),
            (PV_RENDER_OUTPUT_DISPLAY_P3_RGB16, 3u32, PV_SAMPLE_U16),
        ] {
            assert_eq!(
                pv_renderer_render_output(
                    renderer,
                    photo,
                    image,
                    PV_VIEW_FIT,
                    32,
                    0,
                    0,
                    0,
                    spec,
                    cancel,
                    &mut frame,
                ),
                PV_STATUS_OK,
                "{}",
                last_error_text()
            );
            assert!(frame.width > 0 && frame.height > 0);
            assert_eq!(frame.channels, channels);
            assert_eq!(frame.sample_format, format);
            assert_eq!(frame.flags & PV_FRAME_FLAG_ON_GPU, 0);
            assert_eq!(frame.len, u64::from(frame.width * frame.height * channels));
            assert_eq!(pv_frame_free(&mut frame), PV_STATUS_OK);
        }
        assert_eq!(
            pv_renderer_render_output(
                renderer,
                photo,
                image,
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                99,
                cancel,
                &mut frame,
            ),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(frame.data.is_null());

        let mut cancelled_token = ptr::null_mut();
        assert_eq!(pv_cancel_create(&mut cancelled_token), PV_STATUS_OK);
        assert_eq!(pv_cancel_request(cancelled_token), PV_STATUS_OK);
        assert_eq!(
            pv_renderer_render_output(
                renderer,
                photo,
                image,
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT,
                cancelled_token,
                &mut frame,
            ),
            PV_STATUS_CANCELLED
        );
        assert!(frame.data.is_null());
        assert_eq!(pv_cancel_destroy(cancelled_token), PV_STATUS_OK);

        let jpg_out = dir.path().join("out.jpg");
        let jpg_path = cstr(jpg_out.to_str().unwrap());
        let jpeg_opts = pv_export_options {
            format: PV_EXPORT_JPEG,
            quality: 90,
            long_edge: 32,
            replace: 0,
            capture: 1,
            develop: 1,
        };
        let mut export = ptr::null_mut();
        assert_eq!(
            pv_export_create(jpg_path.as_ptr(), &jpeg_opts, &mut export),
            PV_STATUS_OK
        );
        let (mut w, mut h) = (0u32, 0u32);
        assert_eq!(
            pv_export_run(export, photo, image, cancel, &mut w, &mut h),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!(w, 32);
        assert_eq!(h, 24);
        assert!(std::fs::metadata(&jpg_out).unwrap().len() > 0);
        assert_eq!(
            pv_export_run(
                export,
                photo,
                ptr::null_mut(),
                cancel,
                ptr::null_mut(),
                ptr::null_mut()
            ),
            PV_STATUS_EXISTS
        );
        assert_eq!(pv_export_destroy(export), PV_STATUS_OK);

        let tiff_out = dir.path().join("out.tiff");
        let tiff_path = cstr(tiff_out.to_str().unwrap());
        let tiff_opts = pv_export_options {
            format: PV_EXPORT_TIFF,
            quality: 90,
            long_edge: 0,
            replace: 1,
            capture: 1,
            develop: 0,
        };
        assert_eq!(
            pv_export_create(tiff_path.as_ptr(), &tiff_opts, &mut export),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_export_run(export, photo, ptr::null_mut(), cancel, &mut w, &mut h),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert!(w > 0 && h > 0);
        assert!(std::fs::metadata(&tiff_out).unwrap().len() > 0);
        assert_eq!(pv_export_destroy(export), PV_STATUS_OK);

        // Explicit teardown order owned by C# orchestration.
        assert_eq!(pv_cancel_request(cancel), PV_STATUS_OK);
        assert_eq!(pv_renderer_destroy(renderer), PV_STATUS_OK);
        assert_eq!(pv_image_destroy(image), PV_STATUS_OK);
        assert_eq!(pv_frame_free(&mut frame), PV_STATUS_INVALID_ARGUMENT);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
        assert_eq!(pv_cancel_destroy(cancel), PV_STATUS_OK);
    }
}
