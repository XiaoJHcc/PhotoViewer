//! A profile whose DefaultBlackRender is None keeps its own black point instead of
//! subtracting a default black: shadows stay monotonic and no darker than Auto.

use crate::{Layout, cases, chart, develop, dng, embedded_profiles, measure, render};
use rawmakase::camera_profiles::BlackRender;

#[test]
fn black_render_none_shadows_monotonic_and_not_darker_than_auto() {
    let layout = Layout::new();
    let camera = chart::Camera::synthetic();
    let rendered = chart::render(&layout, &camera, chart::Illuminant::D65);
    let dir = tempfile::tempdir().unwrap();
    let develop_with = |black_render: dng::BlackRender, file: &str| {
        let bytes = dng::write(
            &dng::Image {
                width: chart::WIDTH,
                height: chart::HEIGHT,
                camera: &rendered.camera,
                as_shot_neutral: rendered.as_shot_neutral,
                profile: true,
                black_render,
            },
            &camera,
        );
        let path = dir.path().join(file);
        std::fs::write(&path, bytes).unwrap();
        develop(&path)
    };
    let im_none = develop_with(dng::BlackRender::None, "black-render-none.dng");
    let im_auto = develop_with(dng::BlackRender::Auto, "black-render-auto.dng");
    let profiles_none = embedded_profiles(&im_none);
    let profiles_auto = embedded_profiles(&im_auto);
    assert_eq!(profiles_none[0].black_render(), BlackRender::None);
    assert_eq!(profiles_auto[0].black_render(), BlackRender::Auto);

    let cases = cases();
    let default = cases.cases.iter().find(|c| c.name == "default").unwrap();
    let out_none = render(&im_none, &profiles_none, &default.xmp(&cases.base, &[]), 0).unwrap();
    let out_auto = render(&im_auto, &profiles_auto, &default.xmp(&cases.base, &[]), 0).unwrap();
    let ramp: Vec<_> = layout
        .patches
        .iter()
        .filter(|p| p.group == "ramp")
        .cloned()
        .collect();
    assert!(ramp.len() >= 8, "expected a gray ramp in layout");
    let mean01 = |out: &rawmakase::rendered::Rendered, i: usize| {
        measure::patches(out.width, &out.pixels, &ramp[i..i + 1])[0]
            .iter()
            .map(|&c| f64::from(c))
            .sum::<f64>()
            / (3. * 65535.)
    };
    // Non-clipped steps only (exclude the ramp's highlight plateau) so monotonicity
    // is tested below white where each step carries tone information.
    let pairs: Vec<(f64, f64)> = (0..ramp.len())
        .map(|i| (mean01(&out_none, i), mean01(&out_auto, i)))
        .filter(|(n, a)| *n < 0.95 && *a < 0.95)
        .collect();
    assert!(
        pairs.len() >= 8,
        "too few non-clipped ramp steps: {}",
        pairs.len()
    );
    let none_means: Vec<f64> = pairs.iter().map(|p| p.0).collect();
    assert!(
        none_means.windows(2).all(|w| w[1] > w[0]),
        "DefaultBlackRender None gray ramp must be strictly increasing: {none_means:?}"
    );
    assert!(none_means[0] > 0., "black point must stay above zero");
    assert!(
        none_means[0] < 0.1,
        "black point must stay in the dark floor, got {}",
        none_means[0]
    );
    let shadow_pairs: Vec<(f64, f64)> = pairs
        .iter()
        .copied()
        .filter(|(n, a)| *n < 0.2 && *a < 0.2)
        .collect();
    // Auto subtracts a default black in deep shadows; None keeps them lifted.
    assert!(
        shadow_pairs.len() >= 3,
        "too few shadow steps: {shadow_pairs:?}"
    );
    for (n, a) in &shadow_pairs {
        assert!(
            n + 1e-4 >= *a,
            "DefaultBlackRender None shadow must not be darker than Auto: {shadow_pairs:?}"
        );
    }
}
