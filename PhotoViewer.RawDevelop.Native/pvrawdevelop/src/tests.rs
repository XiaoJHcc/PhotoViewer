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
        assert_eq!(size_of::<pv_text>(), 16);
        assert_eq!(offset_of!(pv_text, data), 0);
        assert_eq!(offset_of!(pv_text, len), 8);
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

fn text_to_string(t: &pv_text) -> String {
    assert!(!t.data.is_null());
    unsafe {
        let bytes = std::slice::from_raw_parts(t.data.cast::<u8>(), t.len);
        assert_eq!(t.data.cast::<u8>().add(t.len).read(), 0);
        std::str::from_utf8(bytes).unwrap().to_owned()
    }
}

#[test]
fn xmp_apply_and_packet_round_trip_via_abi_and_free_text() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());

        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );

        assert_eq!(
            pv_photo_xmp_packet(photo, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(pv_text_free(ptr::null_mut()), PV_STATUS_INVALID_ARGUMENT);

        let missing = c"/nonexistent-pv-sidecar-dir/photo.ARW.xmp";
        let sidecar = csidecar(r#"crs:Exposure2012="0.65""#);
        let mut info = pv_text::empty();
        assert_eq!(
            pv_photo_apply_xmp(photo, missing.as_ptr(), sidecar.as_ptr(), 0, &mut info,),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        let info_json = text_to_string(&info);
        assert_eq!(
            info_json,
            "{\"skipped\":[],\"warnings\":[],\"substitute\":null}"
        );
        assert_eq!(pv_text_free(&mut info), PV_STATUS_OK);
        assert!(info.data.is_null() && info.len == 0);
        assert_eq!(pv_text_free(&mut info), PV_STATUS_INVALID_ARGUMENT);

        let mut exposure = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut exposure),
            PV_STATUS_OK
        );
        assert!((exposure - 0.65).abs() < 1e-4, "exposure {exposure}");

        let mut packet_text = pv_text::empty();
        assert_eq!(pv_photo_xmp_packet(photo, &mut packet_text), PV_STATUS_OK);
        let packet_str = text_to_string(&packet_text);
        assert!(packet_text.len == packet_str.len());
        assert!(packet_str.contains("Exposure"), "{packet_str}");
        assert!(packet_str.contains("RawFileName"), "{packet_str}");
        assert_eq!(pv_text_free(&mut packet_text), PV_STATUS_OK);
        let packet_c = cstr(&packet_str);

        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), exposure + 1.5),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_photo_apply_xmp(photo, ptr::null(), packet_c.as_ptr(), 0, &mut info,),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!(pv_text_free(&mut info), PV_STATUS_OK);
        let mut restored = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut restored),
            PV_STATUS_OK
        );
        assert!(
            (restored - exposure).abs() < 1e-4,
            "{restored} != {exposure}"
        );
        let mut can_undo = 1;
        assert_eq!(pv_photo_can_undo(photo, &mut can_undo), PV_STATUS_OK);
        assert_eq!(can_undo, 0, "EditSession must be reset on apply");

        let lenient_sidecar = csidecar(r#"crs:Exposure2012="0.5" crs:PerspectiveUpright="3""#);
        assert_eq!(
            pv_photo_apply_xmp(
                photo,
                missing.as_ptr(),
                lenient_sidecar.as_ptr(),
                1,
                &mut info,
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        let lenient_json = text_to_string(&info);
        assert!(lenient_json.starts_with("{\"skipped\":"), "{lenient_json}");
        assert!(!lenient_json.contains("\"warnings\":[]"), "{lenient_json}");
        assert!(
            lenient_json.contains("PerspectiveUpright"),
            "{lenient_json}"
        );
        assert!(lenient_json.contains("\"substitute\":"), "{lenient_json}");
        assert_eq!(pv_text_free(&mut info), PV_STATUS_OK);

        assert_eq!(
            pv_photo_apply_xmp(photo, ptr::null(), ptr::null(), 0, &mut info),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(info.data.is_null());
        assert_eq!(
            pv_photo_apply_xmp(photo, ptr::null(), sidecar.as_ptr(), 7, &mut info),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(info.data.is_null());

        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

fn csidecar(attrs: &str) -> CString {
    cstr(&format!(
        r#"<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="" xmlns:crs="http://ns.adobe.com/camera-raw-settings/1.0/" {attrs}/></rdf:RDF></x:xmpmeta>"#
    ))
}

#[test]
fn parameter_gesture_steps_undo_once_and_release_starts_new_step() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK
        );

        let mut initial = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut initial);

        assert_eq!(
            pv_photo_set_parameter_gesture(
                photo,
                c"exposure".as_ptr(),
                initial + 0.2,
                PV_GESTURE_HELD,
            ),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_photo_set_parameter_gesture(
                photo,
                c"exposure".as_ptr(),
                initial + 0.4,
                PV_GESTURE_HELD,
            ),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_photo_set_parameter_gesture(photo, c"exposure".as_ptr(), initial, 99),
            PV_STATUS_INVALID_ARGUMENT
        );

        assert_eq!(pv_photo_release_gesture(photo), PV_STATUS_OK);
        assert_eq!(pv_photo_release_gesture(photo), PV_STATUS_OK);

        let mut changed = 0;
        assert_eq!(pv_photo_undo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        let mut value = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value);
        assert!(
            (value - initial).abs() < 1e-4,
            "held sequence must undo in one step: {value}"
        );
        assert_eq!(pv_photo_redo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value);
        assert!((value - (initial + 0.4)).abs() < 1e-4);

        assert_eq!(
            pv_photo_set_parameter_gesture(
                photo,
                c"exposure".as_ptr(),
                initial + 0.6,
                PV_GESTURE_RELEASED,
            ),
            PV_STATUS_OK
        );
        assert_eq!(pv_photo_undo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut value);
        assert!(
            (value - (initial + 0.4)).abs() < 1e-4,
            "edit after Released gesture must be a separate step: {value}"
        );

        assert_eq!(
            pv_photo_release_gesture(ptr::null_mut()),
            PV_STATUS_INVALID_HANDLE
        );
        assert_eq!(
            pv_photo_set_parameter_gesture(
                ptr::null_mut(),
                c"exposure".as_ptr(),
                0.1,
                PV_GESTURE_HELD,
            ),
            PV_STATUS_INVALID_HANDLE
        );

        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, ptr::null_mut(), &mut image),
            PV_STATUS_OK
        );
        let (mut w, mut h) = (0u32, 0u32);
        assert_eq!(pv_image_stats(image, &mut w, &mut h), PV_STATUS_OK);
        assert_eq!((w, h), (64, 48));
        assert_eq!(
            pv_image_stats(image, ptr::null_mut(), &mut h),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_image_stats(image, &mut w, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_image_stats(ptr::null_mut(), &mut w, &mut h),
            PV_STATUS_INVALID_HANDLE
        );

        assert_eq!(pv_image_destroy(image), PV_STATUS_OK);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn recipe_json_snapshot_render_preserves_session_and_history() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK
        );

        let mut exposure0 = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut exposure0);
        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), exposure0 + 0.3),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), exposure0 + 0.6),
            PV_STATUS_OK
        );

        let mut json_text = pv_text::empty();
        assert_eq!(
            pv_photo_recipe_json(photo, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(pv_photo_recipe_json(photo, &mut json_text), PV_STATUS_OK);
        let json_str = text_to_string(&json_text);
        assert!(rawmakase_core::Recipe::from_json(&json_str).is_ok());
        let snap_json_c = cstr(&json_str);
        assert_eq!(pv_text_free(&mut json_text), PV_STATUS_OK);
        assert_eq!(pv_text_free(&mut json_text), PV_STATUS_INVALID_ARGUMENT);

        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), exposure0 + 1.0),
            PV_STATUS_OK
        );
        let mut current_before = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut current_before);
        assert!((current_before - (exposure0 + 1.0)).abs() < 1e-4);
        let mut can_undo_before = 0;
        assert_eq!(pv_photo_can_undo(photo, &mut can_undo_before), PV_STATUS_OK);
        assert_eq!(can_undo_before, 1);

        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, ptr::null_mut(), &mut image),
            PV_STATUS_OK
        );
        let mut renderer = ptr::null_mut();
        assert_eq!(pv_renderer_create(ctx, &mut renderer), PV_STATUS_OK);

        let mut frame = pv_frame::empty();
        assert_eq!(
            pv_renderer_render_output_recipe_json(
                renderer,
                photo,
                image,
                snap_json_c.as_ptr(),
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT,
                ptr::null_mut(),
                &mut frame,
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert!(frame.width > 0 && frame.height > 0);
        assert_eq!(frame.channels, 4);
        assert_eq!(frame.sample_format, PV_SAMPLE_F16_BITS);
        assert_eq!(frame.len, u64::from(frame.width * frame.height * 4));
        assert_eq!(pv_frame_free(&mut frame), PV_STATUS_OK);

        let mut current_after = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut current_after);
        assert!((current_after - current_before).abs() < 1e-6);
        let mut can_undo_after = 0;
        assert_eq!(pv_photo_can_undo(photo, &mut can_undo_after), PV_STATUS_OK);
        assert_eq!(can_undo_after, can_undo_before);

        let mut changed = 0;
        assert_eq!(pv_photo_undo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        let mut after_undo = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut after_undo);
        assert!(
            (after_undo - (exposure0 + 0.6)).abs() < 1e-4,
            "history step count changed by snapshot render: {after_undo}"
        );

        let bad_json = c"{not a recipe json";
        assert_ne!(
            pv_renderer_render_output_recipe_json(
                renderer,
                photo,
                image,
                bad_json.as_ptr(),
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT,
                ptr::null_mut(),
                &mut frame,
            ),
            PV_STATUS_OK
        );
        assert!(frame.data.is_null());
        assert_eq!(
            pv_renderer_render_output_recipe_json(
                renderer,
                photo,
                image,
                ptr::null(),
                PV_VIEW_FIT,
                32,
                0,
                0,
                0,
                PV_RENDER_OUTPUT_LINEAR_SCRGB_RGBA16_FLOAT,
                ptr::null_mut(),
                &mut frame,
            ),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert!(frame.data.is_null());

        assert_eq!(pv_renderer_destroy(renderer), PV_STATUS_OK);
        assert_eq!(pv_image_destroy(image), PV_STATUS_OK);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn export_run_recipe_json_preserves_session_history_and_writes_files() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK
        );
        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, ptr::null_mut(), &mut image),
            PV_STATUS_OK
        );

        let mut base_exposure = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut base_exposure);
        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), base_exposure + 0.3),
            PV_STATUS_OK
        );

        let mut json_text = pv_text::empty();
        assert_eq!(pv_photo_recipe_json(photo, &mut json_text), PV_STATUS_OK);
        let snap_json = cstr(&text_to_string(&json_text));
        assert_eq!(pv_text_free(&mut json_text), PV_STATUS_OK);

        assert_eq!(
            pv_photo_set_parameter(photo, c"exposure".as_ptr(), base_exposure + 0.8),
            PV_STATUS_OK
        );
        let mut session_exposure = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut session_exposure);

        let jpg_path = dir.path().join("queued-snapshot.jpg");
        let jpg_c = cstr(jpg_path.to_str().unwrap());
        let opts = pv_export_options {
            format: PV_EXPORT_JPEG,
            quality: 88,
            long_edge: 32,
            replace: 0,
            capture: 1,
            develop: 1,
        };
        let mut export = ptr::null_mut();
        assert_eq!(
            pv_export_create(jpg_c.as_ptr(), &opts, &mut export),
            PV_STATUS_OK
        );
        let (mut w, mut h) = (0u32, 0u32);
        assert_eq!(
            pv_export_run_recipe_json(
                export,
                photo,
                image,
                snap_json.as_ptr(),
                ptr::null_mut(),
                &mut w,
                &mut h,
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert_eq!((w, h), (32, 24));
        assert!(std::fs::metadata(&jpg_path).unwrap().len() > 0);
        assert_eq!(pv_export_destroy(export), PV_STATUS_OK);

        let tiff_path = dir.path().join("queued-export-no-image.tiff");
        let tiff_c = cstr(tiff_path.to_str().unwrap());
        let tiff_opts = pv_export_options {
            format: PV_EXPORT_TIFF,
            quality: 90,
            long_edge: 0,
            replace: 0,
            capture: 1,
            develop: 1,
        };
        assert_eq!(
            pv_export_create(tiff_c.as_ptr(), &tiff_opts, &mut export),
            PV_STATUS_OK
        );
        assert_eq!(
            pv_export_run_recipe_json(
                export,
                photo,
                ptr::null_mut(),
                snap_json.as_ptr(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
            ),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert!(std::fs::metadata(&tiff_path).unwrap().len() > 0);

        let never_path = dir.path().join("never-written.jpg");
        let never_c = cstr(never_path.to_str().unwrap());
        assert_eq!(pv_export_destroy(export), PV_STATUS_OK);
        assert_eq!(
            pv_export_create(never_c.as_ptr(), &opts, &mut export),
            PV_STATUS_OK
        );
        let bad_json = c"{broken json";
        assert_ne!(
            pv_export_run_recipe_json(
                export,
                photo,
                image,
                bad_json.as_ptr(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
            ),
            PV_STATUS_OK
        );
        assert!(!never_path.exists());
        assert_eq!(pv_export_destroy(export), PV_STATUS_OK);

        let mut after_exposure = 0.0f32;
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut after_exposure);
        assert!(
            (after_exposure - session_exposure).abs() < 1e-6,
            "session parameter changed by snapshot export: {after_exposure}"
        );
        let mut changed = 0;
        assert_eq!(pv_photo_undo(photo, &mut changed), PV_STATUS_OK);
        assert_eq!(changed, 1);
        pv_photo_get_parameter(photo, c"exposure".as_ptr(), &mut after_exposure);
        assert!(
            (after_exposure - (base_exposure + 0.3)).abs() < 1e-4,
            "History changed by snapshot export: {after_exposure}"
        );

        assert_eq!(pv_image_destroy(image), PV_STATUS_OK);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn cancel_reset_allows_reusing_handle_for_next_task() {
    unsafe {
        let mut cancel = ptr::null_mut();
        assert_eq!(pv_cancel_create(&mut cancel), PV_STATUS_OK);
        assert_eq!(pv_cancel_request(cancel), PV_STATUS_OK);
        let mut state = 0;
        assert_eq!(pv_cancel_is_cancelled(cancel, &mut state), PV_STATUS_OK);
        assert_eq!(state, 1);

        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), cancel, &mut photo),
            PV_STATUS_CANCELLED
        );
        assert!(photo.is_null());

        assert_eq!(pv_cancel_reset(cancel), PV_STATUS_OK);
        assert_eq!(pv_cancel_is_cancelled(cancel, &mut state), PV_STATUS_OK);
        assert_eq!(state, 0);
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), cancel, &mut photo),
            PV_STATUS_OK,
            "{}",
            last_error_text()
        );
        assert!(!photo.is_null());

        let mut image = ptr::null_mut();
        assert_eq!(
            pv_image_decode_full(photo, cancel, &mut image),
            PV_STATUS_OK
        );
        assert_eq!(pv_cancel_reset(ptr::null_mut()), PV_STATUS_INVALID_HANDLE);

        assert_eq!(pv_image_destroy(image), PV_STATUS_OK);
        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_cancel_destroy(cancel), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}

#[test]
fn uses_ai_denoise_distinguishes_switch_from_default_amount() {
    unsafe {
        let dir = tempfile::tempdir().unwrap();
        let png_path = write_test_png(dir.path());
        let path = cstr(png_path.to_str().unwrap());
        let ctx = make_context(PV_GPU_OFF);
        let mut photo = ptr::null_mut();
        assert_eq!(
            pv_photo_open(ctx, path.as_ptr(), ptr::null_mut(), &mut photo),
            PV_STATUS_OK
        );

        let mut amount = 0.0f32;
        assert_eq!(
            pv_photo_get_parameter(photo, c"ai_denoise_amount".as_ptr(), &mut amount),
            PV_STATUS_OK
        );
        assert!((amount - 0.5).abs() < 1e-5, "default amount {amount}");

        let mut uses = -1;
        assert_eq!(pv_photo_uses_ai_denoise(photo, &mut uses), PV_STATUS_OK);
        assert_eq!(
            uses, 0,
            "disabled switch must not report uses_ai_denoise even at default Amount 0.5"
        );

        assert_eq!(
            pv_photo_set_parameter(photo, c"ai_denoise_amount".as_ptr(), 0.75),
            PV_STATUS_OK
        );
        assert_eq!(pv_photo_uses_ai_denoise(photo, &mut uses), PV_STATUS_OK);
        assert_eq!(
            uses, 0,
            "raising Amount alone while disabled still does not use AI Denoise"
        );

        assert_eq!(
            pv_photo_uses_ai_denoise(photo, ptr::null_mut()),
            PV_STATUS_INVALID_ARGUMENT
        );
        assert_eq!(
            pv_photo_uses_ai_denoise(ptr::null_mut(), &mut uses),
            PV_STATUS_INVALID_HANDLE
        );

        assert_eq!(pv_photo_destroy(photo), PV_STATUS_OK);
        assert_eq!(pv_context_destroy(ctx), PV_STATUS_OK);
    }
}
