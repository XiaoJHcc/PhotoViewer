//! How a camera profile's tone curve renders in HDR.
//!
//! An HDR profile (DNG 1.7 `ProfileDynamicRange` 1) maps
//! [`super::overrange`]-encoded values by the public DNG 1.7 overrange rule:
//! its curve maps the encoded value, extended above encoded 1 along the slope
//! there ([`HdrTone::Overrange`]).
//!
//! An ordinary SDR profile's curve is defined on 0–1 only. Without a measured
//! extension for it, only curves that never rise above identity (a linear curve
//! or a gamma below 1's output, such as `x` or `x.powf(1.25)`) render in HDR,
//! as the identity scene value ([`HdrTone::Identity`]). Any ordinary curve that
//! brightens above identity is unsupported in HDR: [`HdrTone::ordinary`] returns
//! an error rather than approximating a camera maker's HDR extension.
use anyhow::{Result, bail};

/// Where an ordinary curve's HDR rendering takes each channel through the curve in
/// place of DNG RGBTone: from half white to white of RGBTone's largest channel (log2),
/// smoothly ([`channels_above_white`]).
pub const CHANNELS: [f32; 2] = [-1., 0.];

/// An ordinary curve's HDR rendering of `p` (linear ProPhoto, the curve's input) whose
/// RGBTone rendering is `q`: RGBTone below half white, each channel through `curve` at
/// white and above. For a non-brightening identity curve this leaves RGBTone's result
/// in place below half white and follows the curve above white.
pub fn channels_above_white(p: [f32; 3], q: [f32; 3], curve: impl Fn(f32) -> f32) -> [f32; 3] {
    let top = q.into_iter().fold(0f32, f32::max);
    let t = smoothstep(CHANNELS[0], CHANNELS[1], top.max(1e-12).log2());
    if t <= 0. {
        return q;
    }
    std::array::from_fn(|c| q[c] + t * (curve(p[c].max(0.)) - q[c]))
}

/// Hermite smoothstep from 0 at `a` to 1 at `b`.
pub(super) fn smoothstep(a: f32, b: f32, x: f32) -> f32 {
    let t = ((x - a) / (b - a)).clamp(0., 1.);
    t * t * (3. - 2. * t)
}

/// A profile tone curve's HDR rendering, restricted to what is supported without
/// Camera Raw's proprietary HDR extension measurements.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum HdrTone {
    /// The DNG 1.7 overrange rule, for HDR profiles (`ProfileDynamicRange` 1).
    Overrange,
    /// A curve that never brightens above identity: the scene value itself.
    Identity,
}

impl HdrTone {
    /// The HDR rendering of an ordinary SDR profile's `tone` points. Returns
    /// `Identity` for curves that never rise above identity and an error for every
    /// other ordinary curve, whose HDR extension is unsupported in this version.
    pub fn ordinary(tone: &[[f32; 2]]) -> Result<Self> {
        let curve = |x: f32| super::evaluate_tone(tone, x);
        if (1..=512).all(|i| {
            let x = i as f32 / 512.;
            curve(x) <= x * (1. + 1e-4)
        }) {
            return Ok(Self::Identity);
        }
        bail!(crate::error::Invalid::new(
            "Ordinary SDR profile tone curves that brighten above identity are not supported in HDR (supported: DNG 1.7 overrange HDR profiles and non-brightening identity curves)"
        ));
    }

    /// The rendered value of scene value `x` (linear, 1 = graphics white) through the
    /// curve `tone`, unbounded above.
    pub fn evaluate(&self, tone: &[[f32; 2]], x: f32) -> f32 {
        if x.is_nan() || x <= 0. {
            return 0.;
        }
        match self {
            Self::Overrange => {
                let e = super::overrange::encode(x);
                let y = if e <= 1. {
                    super::evaluate_tone(tone, e)
                } else {
                    // The DNG 1.7 slope extension above encoded white, over the last 0.001.
                    let top = super::evaluate_tone(tone, 1.);
                    top + (e - 1.) * (top - super::evaluate_tone(tone, 0.999)) / 0.001
                };
                super::overrange::decode(y)
            }
            Self::Identity => x,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn points(f: impl Fn(f32) -> f32) -> Vec<[f32; 2]> {
        (0..=256)
            .map(|i| {
                let x = i as f32 / 256.;
                [x, f(x)]
            })
            .collect()
    }

    #[test]
    fn curves_that_never_brighten_render_the_scene() {
        for tone in [points(|x| x), points(|x| x.powf(1.25)), points(|x| x * x)] {
            let hdr = HdrTone::ordinary(&tone).unwrap();
            assert_eq!(hdr, HdrTone::Identity);
            assert_eq!(hdr.evaluate(&tone, 3.5), 3.5);
            assert_eq!(hdr.evaluate(&tone, f32::NAN), 0.);
            assert_eq!(hdr.evaluate(&tone, -1.), 0.);
        }
    }

    #[test]
    fn ordinary_curves_that_brighten_are_explicitly_unsupported() {
        for tone in [
            super::super::default_tone(),
            points(|x| x.powf(0.8)),
            points(|x| 1.055 * x.max(0.0031308).powf(1. / 2.4) - 0.055),
        ] {
            let error = HdrTone::ordinary(&tone).unwrap_err();
            assert!(
                error.to_string().contains("not supported in HDR"),
                "{error}"
            );
            assert!(
                error.downcast_ref::<crate::error::Invalid>().is_some(),
                "typed invalid profile tone curve error: {error:?}"
            );
        }
    }

    #[test]
    fn identity_curves_blend_through_channels_above_white() {
        let points = points(|x| x);
        let tone = HdrTone::ordinary(&points).unwrap();
        let curve = |x: f32| tone.evaluate(&points, x);
        let dim = [0.1, 0.05, 0.02];
        let q = super::super::rgb_tone(dim, curve);
        assert_eq!(channels_above_white(dim, q, curve), q);
        let warm = [1.2, 0.6, 0.2];
        let q = super::super::rgb_tone(warm, curve);
        assert_eq!(channels_above_white(warm, q, curve), q);
    }

    #[test]
    fn hdr_profiles_follow_the_overrange_rule() {
        let linear = vec![[0., 0.], [1., 1.]];
        let tone = HdrTone::Overrange;
        for x in [0.01, 0.5, 1., 4., 16.] {
            assert!((tone.evaluate(&linear, x) / x - 1.).abs() < 1e-3, "{x}");
        }
        // Above 16 (encoded 1) the slope extension continues the identity.
        assert!((tone.evaluate(&linear, 40.) / 40. - 1.).abs() < 0.01);
    }
}
