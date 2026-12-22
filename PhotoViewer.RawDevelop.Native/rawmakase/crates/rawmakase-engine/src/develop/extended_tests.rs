//! Signed, unclipped extended-sRGB preview renders: the curve, vignette, finishing
//! bounds, pyramid Fit and 100% region paths, and normal-path isolation.
use super::*;
use crate::camera_data::{CameraImage, Metadata};
use crate::camera_profiles::CameraProfile;
use crate::color::{OutputSpace, srgb_decode, srgb_encode};
use crate::model::effects::VignetteStyle;
use crate::model::recipe::Recipe;
use crate::rendered::Rendered;
use rawmakase_cancel::Cancel;
use std::sync::Arc;

/// A 960×720 camera image with saturated colors, dark tones and highlights above
/// sensor white, and a recipe with strong color and finishing controls, chosen so
/// development pushes channels below 0 and above 1.
pub(crate) fn extended_fixture() -> (CameraImage, Recipe) {
    let (w, h) = (960, 720);
    let metadata = Metadata {
        width: w,
        height: h,
        wb: [1.1, 1., 1.2],
        daylight_wb: [1., 1., 1.],
        cam_xyz: [[0.62, 0.24, 0.04], [0.08, 0.82, 0.06], [0.02, 0.12, 0.68]],
        ..Default::default()
    };
    let pixels = (0..w * h)
        .map(|i| {
            let (x, y) = ((i % w) as f32 / w as f32, (i / w) as f32 / h as f32);
            let patch = (x * 8.).floor() as u32 % 4 + 4 * ((y * 6.).floor() as u32 % 4);
            match patch {
                0 => [0.04 + 0.08 * x, 0.02, 0.01],
                1 => [0.01, 0.35 + 0.3 * y, 0.02],
                2 => [0.02, 0.03, 0.4 + 0.2 * x],
                3 => [1.4 * x + 0.3, 0.05, 0.02],
                4 => [0.9, 0.8, 0.02],
                5 => [0.03, 0.9, 0.7],
                6 => [0.8, 0.05, 1.3 * (1. - y)],
                7 => [1.8 + x, 0.6 * x, 0.1],
                8 => [0.01, 0.01, 0.01],
                9 => [0.2, 0.2, 0.2],
                10 => [2.2, 1.9, 1.6],
                _ => [0.4 * y, 0.25, 0.5 + 0.3 * x],
            }
        })
        .collect();
    let im = CameraImage {
        width: w,
        height: h,
        pixels,
        metadata: metadata.clone(),
        recovered: Default::default(),
        fast: false,
        scale_factor: 1.,
        scale_clipped: 0,
        hdr: Default::default(),
        infrared: Default::default(),
    };
    let profile = CameraProfile::camera_matrix_default(&metadata)
        .unwrap()
        .with_test_tables();
    let recipe = Recipe {
        profile: Some(Arc::new(profile)),
        exposure: 0.6,
        contrast: 0.3,
        saturation: 0.8,
        vibrance: 0.4,
        sharpening: 0.6,
        effects: crate::model::effects::Effects {
            vignette: -0.6,
            grain: 0.5,
            ..Default::default()
        },
        ..Default::default()
    };
    (im, recipe)
}

fn bits_equal(a: &Rendered, b: &Rendered) -> bool {
    (a.width, a.height) == (b.width, b.height)
        && a.pixels.len() == b.pixels.len()
        && a.pixels
            .iter()
            .zip(&b.pixels)
            .all(|(p, q)| (0..3).all(|c| p[c].to_bits() == q[c].to_bits()))
}

#[test]
fn signed_srgb_curve_round_trips_negative_and_overrange() {
    for lin in [
        -4.0,
        -1.0,
        -0.5,
        -0.04045 / 12.92 * 0.5,
        -1e-4,
        0.0,
        0.001,
        0.0031308,
        0.18,
        0.5,
        1.0,
        2.0,
        4.0,
        16.0,
    ] {
        let enc = srgb_encode(lin);
        let back = srgb_decode(enc);
        assert!(
            (back - lin).abs() <= 1e-5 * lin.abs().max(1e-3),
            "lin {lin}: encoded {enc}, decoded back {back}"
        );
        assert_eq!(OutputSpace::Srgb.encode(lin).to_bits(), enc.to_bits());
        assert_eq!(OutputSpace::Srgb.decode(enc).to_bits(), back.to_bits());
        if lin < 0. {
            assert!(enc < 0., "negative linear {lin} must encode negative");
        }
        if lin > 1. {
            assert!(enc > 1., "above-white linear {lin} must encode above 1");
        }
    }
}

#[test]
fn extended_vignette_keeps_bright_values_distinct_above_one_and_negatives_unclamped() {
    let one_five = [1.5; 3];
    let four = [4.0; 3];
    for style in [
        VignetteStyle::PaintOverlay,
        VignetteStyle::HighlightPriority,
        VignetteStyle::ColorPriority,
    ] {
        for amount in [-0.6, -0.3, 0.3, 0.6] {
            let e = crate::model::effects::Effects {
                vignette_style: style,
                vignette: amount,
                vignette_highlights: 0.4,
                ..Default::default()
            };
            let v = effects::PostCropVignette::new(&e, [240, 180]).unwrap();
            for mask in [0.1, 0.25, 0.4] {
                let a = v.apply_extended(one_five, mask);
                let b = v.apply_extended(four, mask);
                for c in 0..3 {
                    assert!(
                        a[c] > 1.0 && b[c] > 1.0 && b[c] > a[c],
                        "{style:?} amount {amount} mask {mask} ch {c}: 1.5 -> {}, 4 -> {} (expected both >1 and distinct)",
                        a[c],
                        b[c]
                    );
                }
                // Darkening never clamps negative light to black.
                if amount < 0. {
                    let neg = v.apply_extended([-0.6, -1.5, -3.0], mask);
                    for c in 0..3 {
                        assert!(
                            neg[c] < 0. && neg[c].is_finite(),
                            "{style:?} amount {amount}: negative input clipped at {neg:?}"
                        );
                    }
                }
            }
            // Negative inputs never hit a flat zero plateau under any style.
            for mask in [0.0, 0.5, 1.0] {
                for input in [-0.25, -0.5, -2.0] {
                    let out = v.apply_extended([input, input * 0.5, input * 2.0], mask);
                    assert!(out.iter().all(|x| x.is_finite()));
                    let out_near = v.apply_extended([input - 0.01, input * 0.5, input * 2.0], mask);
                    assert_ne!(out[0].to_bits(), out_near[0].to_bits());
                }
            }
        }
    }

    // No vignette and no grain leave negative samples untouched.
    let r = Recipe::default();
    let mut im = Rendered {
        width: 2,
        height: 1,
        pixels: vec![[-0.5, 2.0, -0.02], [-4.0, 0.1, 4.0]],
    };
    let before = im.pixels.clone();
    effects::spatial_finish_extended(&mut im, &r, [0, 0], [2, 1], 1.);
    assert_eq!(im.pixels, before);
}

#[test]
fn vignette_extended_matches_in_gamut_and_keeps_extended_values() {
    for style in [
        VignetteStyle::HighlightPriority,
        VignetteStyle::ColorPriority,
        VignetteStyle::PaintOverlay,
    ] {
        for amount in [-0.7, 0.7] {
            let e = crate::model::effects::Effects {
                vignette_style: style,
                vignette: amount,
                ..Default::default()
            };
            let v = effects::PostCropVignette::new(&e, [200, 160]).unwrap();
            for mask in [0.2, 0.6, 0.9] {
                let in_gamut = [0.08, 0.25, 0.4];
                let normal = v.apply(in_gamut, mask, OutputSpace::Srgb);
                let extended = v.apply_extended(in_gamut, mask);
                for c in 0..3 {
                    if normal[c] > 0.001 && normal[c] < 0.999 {
                        assert!(
                            (normal[c] - extended[c]).abs() < 1e-5,
                            "{style:?} {amount}: normal {} vs extended {}",
                            normal[c],
                            extended[c]
                        );
                    }
                }
                for input in [[-0.5, -0.2, -1.0], [1.5, 3.0, 5.0]] {
                    let out = v.apply_extended(input, mask);
                    assert!(out.iter().all(|x| x.is_finite()), "{style:?} {out:?}");
                }
            }
        }
    }
}

#[test]
fn extended_finishing_and_resize_do_not_clip() {
    let mut im = crate::rendered::Rendered {
        width: 16,
        height: 4,
        pixels: (0..64)
            .map(|i| {
                if i % 4 < 2 {
                    [-0.4, 0.3, 1.8]
                } else {
                    [0.9, -0.1, 0.7]
                }
            })
            .collect(),
    };
    let r = Recipe {
        sharpening: 0.8,
        ..Default::default()
    };
    quality::sharpen_extended(&mut im, &r, 1., None, OutputSpace::Srgb, Cancel::NEVER).unwrap();
    assert!(
        im.pixels.iter().flatten().any(|v| *v < 0.) && im.pixels.iter().flatten().any(|v| *v > 1.),
        "extended sharpen clipped its range"
    );
    let mut clamped = im.clone();
    clamped.pixels.iter_mut().for_each(|p| {
        for v in p {
            *v = v.clamp(0., 1.);
        }
    });
    quality::sharpen_with_radius(&mut clamped, &r, 1., None, OutputSpace::Srgb, Cancel::NEVER)
        .unwrap();
    assert!(
        clamped
            .pixels
            .iter()
            .flatten()
            .all(|v| (0. ..=1.).contains(v))
    );

    let e = crate::model::effects::Effects {
        grain: 0.8,
        vignette: -0.5,
        ..Default::default()
    };
    let r = Recipe {
        effects: e,
        ..Default::default()
    };
    let mut spatial = crate::rendered::Rendered {
        width: 16,
        height: 16,
        pixels: (0..256)
            .map(|i| {
                if i % 3 == 0 {
                    [4.0, 3.0, 2.5]
                } else {
                    [-0.4, -0.2, 0.3]
                }
            })
            .collect(),
    };
    effects::spatial_finish_extended(&mut spatial, &r, [0, 0], [16, 16], 1.);
    assert!(spatial.pixels.iter().flatten().any(|v| *v < 0.));
    assert!(spatial.pixels.iter().flatten().any(|v| *v > 1.));
    assert!(spatial.pixels.iter().flatten().all(|v| v.is_finite()));

    let mut big = crate::rendered::Rendered {
        width: 128,
        height: 128,
        pixels: (0..128 * 128)
            .map(|i| {
                if (i / 128) < 64 && (i % 128) < 64 {
                    [-0.8, -0.5, 3.0]
                } else {
                    [2.0, 4.0, 0.5]
                }
            })
            .collect(),
    };
    big = quality::resize_unbounded(big, 64);
    assert_eq!((big.width, big.height), (64, 64));
    assert!(big.pixels.iter().flatten().any(|v| *v < 0.));
    assert!(big.pixels.iter().flatten().any(|v| *v > 1.));
}

#[test]
fn extended_preview_covers_fit_pyramid_full_and_region_and_isolates_normal_render() {
    let (im, recipe) = extended_fixture();
    let mut fresh = PreviewRenderer::default();
    let views = [
        (0, None),
        (240, None),
        (0, Some([120, 90, 300, 220])),
        (0, Some([300, 200, 450, 360])),
    ];
    let mut normals = Vec::new();
    for (max_edge, region) in views {
        let normal = fresh
            .render(&im, &recipe, max_edge, region, Cancel::NEVER)
            .unwrap();
        assert!(
            normal
                .pixels
                .iter()
                .flatten()
                .all(|v| (0. ..=1.).contains(v))
        );
        normals.push(normal);
    }

    let mut extended_renderer = PreviewRenderer::default();
    extended_renderer.set_judged(false);
    for ((max_edge, region), normal) in views.into_iter().zip(&normals) {
        let (ext, used_gpu) = extended_renderer
            .render_extended_srgb(&im, &recipe, max_edge, region, Cancel::NEVER)
            .unwrap();
        assert!(!used_gpu, "default renderer has no GPU");
        assert_eq!((ext.width, ext.height), (normal.width, normal.height));
        assert_eq!(ext.pixels.len(), ext.width as usize * ext.height as usize);
        assert!(ext.pixels.iter().flatten().all(|v| v.is_finite()));
        let min = ext
            .pixels
            .iter()
            .flatten()
            .copied()
            .fold(f32::INFINITY, f32::min);
        let max = ext
            .pixels
            .iter()
            .flatten()
            .copied()
            .fold(f32::NEG_INFINITY, f32::max);
        assert!(
            min < -1e-3 && max > 1. + 1e-3,
            "expected negative and above-1 samples in {max_edge:?} {region:?}, got {min}..{max}"
        );
        // Where extended output is in the unit interval and unsharpened differences
        // are absent it tracks the develop color; overall range spans wide.
        assert!(max - min > 1.0, "range too narrow: {min}..{max}");
    }

    // Ordinary renders on the same renderer, caches and pyramid still match a
    // fresh CPU renderer bit for bit.
    for ((max_edge, region), normal) in views.into_iter().zip(&normals) {
        let after = extended_renderer
            .render(&im, &recipe, max_edge, region, Cancel::NEVER)
            .unwrap();
        assert!(
            bits_equal(&after, normal),
            "normal render changed after extended render at {max_edge:?} {region:?}"
        );
    }

    // A threshold view is refused rather than mixed into extended pixels, and
    // removing it restores extended rendering.
    extended_renderer.set_threshold(Some(crate::rendered::ClipSide::Highlights));
    assert!(
        extended_renderer
            .render_extended_srgb(&im, &recipe, 240, None, Cancel::NEVER)
            .is_err()
    );
    extended_renderer.set_threshold(None);
    let (again, _) = extended_renderer
        .render_extended_srgb(&im, &recipe, 240, None, Cancel::NEVER)
        .unwrap();
    assert!(bits_equal(&again, &{
        let mut r = PreviewRenderer::default();
        r.render_extended_srgb(&im, &recipe, 240, None, Cancel::NEVER)
            .unwrap()
            .0
    }));

    // A cancelled render errors and leaves the renderer usable.
    let flag = std::sync::atomic::AtomicBool::new(true);
    let cancel = Cancel::new(&flag);
    assert!(
        extended_renderer
            .render_extended_srgb(&im, &recipe, 0, None, cancel)
            .is_err()
    );
    let (after_cancel, _) = extended_renderer
        .render_extended_srgb(&im, &recipe, 240, None, Cancel::NEVER)
        .unwrap();
    assert!(bits_equal(&again, &after_cancel));
}

#[test]
fn extended_mode_does_not_disturb_the_stages_space_assertion() {
    let (im, mut recipe) = extended_fixture();
    // ProPhoto-judged or other spaces never enter `Stages::space` for extended
    // sRGB: the renderer's stages stay in sRGB and `render_base` agrees.
    recipe.hdr.enabled = false;
    let mut p = PreviewRenderer::default();
    let (ext, _) = p
        .render_extended_srgb(&im, &recipe, 0, Some([0, 0, 64, 64]), Cancel::NEVER)
        .unwrap();
    assert_eq!((ext.width, ext.height), (64, 64));
    assert!(ext.pixels.iter().flatten().all(|v| v.is_finite()));
}
