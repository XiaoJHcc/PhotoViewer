//! Rendering an image with a recipe, as a view of an editor shows it: the
//! whole photo at a size, or a region at 100%, with a reduced draft first when
//! the full frame will be slow. On the CPU, or with a `gpu-*` feature on the
//! context's GPU, as pixels.
use crate::{Context, Error, Image, Recipe, Result};
use half::f16;
use rawmakase_cancel::Cancel;
use rawmakase_engine::develop::PreviewRenderer;
use rawmakase_engine::develop::draft::{Drafts, draft_edge};
#[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
use rawmakase_engine::develop::{gpu, quality::Output};
use rawmakase_model::camera_data::CameraImage;
use rawmakase_model::color::{mul, srgb_decode, srgb_encode};
use rawmakase_model::rendered::{Rendered, unit_to_u8};
use rayon::prelude::*;
use std::sync::{Arc, Weak};
use std::time::Instant;

/// What part of a photo a render shows.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum View {
    /// The whole photo at its full size ([`Image::output_size`]).
    Full,
    /// The whole photo, its long edge at most this many pixels, at least 1:
    /// a long edge of 0 is [`ErrorKind::Invalid`](crate::ErrorKind::Invalid).
    Fit(u32),
    /// A region at 100%: `[x, y, width, height]` in the pixels of the photo
    /// rendered in full ([`Image::output_size`]).
    Region([u32; 4]),
}

impl View {
    /// The long edge the whole photo is rendered within, 0 for its full size
    /// as the engine takes it, or `None` for a region. A fit within no
    /// pixels at all is refused.
    pub(crate) fn whole_edge(self) -> Result<Option<u32>> {
        match self {
            View::Full => Ok(Some(0)),
            View::Fit(0) => Err(Error::of(
                rawmakase_model::error::Invalid::new(
                    "A view's long edge must be above 0 pixels; View::Full renders the full size",
                )
                .into(),
            )),
            View::Fit(edge) => Ok(Some(edge)),
            View::Region(_) => Ok(None),
        }
    }
}

/// Rendered pixels: encoded sRGB, rows from the top. A frame rendered on the
/// GPU is finished there and holds 8-bit values; one rendered on the CPU holds
/// floats.
pub struct Frame {
    pixels: Pixels,
    view: View,
    draft: bool,
    gpu: bool,
}

/// A frame's pixels, as the renderer made them.
enum Pixels {
    /// From the CPU's finishing, in floats.
    Float(Rendered),
    /// Finished on the GPU and read back as 8-bit RGBA, opaque.
    #[cfg_attr(
        not(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12")),
        allow(dead_code)
    )]
    Rgba8 {
        width: u32,
        height: u32,
        rgba: Vec<u8>,
    },
}

impl Frame {
    fn new(pixels: Pixels, view: View, draft: bool, gpu: bool) -> Self {
        Self {
            pixels,
            view,
            draft,
            gpu,
        }
    }

    /// The frame's width in pixels.
    pub fn width(&self) -> u32 {
        match &self.pixels {
            Pixels::Float(r) => r.width,
            Pixels::Rgba8 { width, .. } => *width,
        }
    }

    /// The frame's height in pixels.
    pub fn height(&self) -> u32 {
        match &self.pixels {
            Pixels::Float(r) => r.height,
            Pixels::Rgba8 { height, .. } => *height,
        }
    }

    /// Whether the GPU rendered it, wholly or in part. A recipe the GPU port
    /// doesn't cover renders on the CPU, and so does a renderer once the GPU
    /// reported an error to it; a frame too large for the device's textures is
    /// finished on the CPU, and developed on the GPU only when its samples fit
    /// the device's buffers. A device
    /// lost or destroyed is not recovered: renders on it fail, and today may
    /// panic in wgpu, so an app that loses its device makes a new context.
    pub fn on_gpu(&self) -> bool {
        self.gpu
    }

    /// The view it shows. A region's draft is smaller than the region, and is
    /// stretched over it.
    pub fn view(&self) -> View {
        self.view
    }

    /// Whether this is a reduced draft, which the view's full frame follows.
    pub fn is_draft(&self) -> bool {
        self.draft
    }

    /// The pixels as 8-bit RGBA, opaque: what a canvas or a texture takes.
    pub fn rgba8(&self) -> Vec<u8> {
        let rendered = match &self.pixels {
            Pixels::Float(r) => r,
            Pixels::Rgba8 { rgba, .. } => return rgba.clone(),
        };
        let mut out = vec![255; rendered.pixels.len() * 4];
        // Rows of a megapixel frame convert in a millisecond or two across
        // cores, and in several on one.
        out.par_chunks_mut(4 * 4096)
            .zip(rendered.pixels.par_chunks(4096))
            .for_each(|(out, pixels)| {
                for (out, pixel) in out.as_chunks_mut::<4>().0.iter_mut().zip(pixels) {
                    out[0] = unit_to_u8(pixel[0]);
                    out[1] = unit_to_u8(pixel[1]);
                    out[2] = unit_to_u8(pixel[2]);
                }
            });
        out
    }

    /// The pixels as 8-bit RGBA, opaque, without a copy.
    pub fn into_rgba8(self) -> Vec<u8> {
        match self.pixels {
            Pixels::Rgba8 { rgba, .. } => rgba,
            Pixels::Float(_) => self.rgba8(),
        }
    }

    /// The pixels as 8-bit RGB.
    pub fn rgb8(&self) -> Vec<u8> {
        match &self.pixels {
            Pixels::Float(r) => r.rgb8(),
            Pixels::Rgba8 { rgba, .. } => (rgba.as_chunks::<4>().0.iter())
                .flat_map(|p| [p[0], p[1], p[2]])
                .collect(),
        }
    }

    /// The pixels as 16-bit RGB. A frame finished on the GPU has 8-bit
    /// values, which this widens.
    pub fn rgb16(&self) -> Vec<u16> {
        match &self.pixels {
            Pixels::Float(r) => r.rgb16(),
            Pixels::Rgba8 { rgba, .. } => (rgba.as_chunks::<4>().0.iter())
                .flat_map(|p| [p[0], p[1], p[2]].map(|v| u16::from(v) * 257))
                .collect(),
        }
    }
}

impl std::fmt::Debug for Frame {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Frame")
            .field("width", &self.width())
            .field("height", &self.height())
            .field("view", &self.view)
            .field("draft", &self.draft)
            .field("on_gpu", &self.gpu)
            .finish_non_exhaustive()
    }
}

/// A renderer for one view of a photo being edited: on the context's GPU when
/// it has one (a `gpu-*` feature, `ContextBuilder::gpu`),
/// and on the CPU otherwise, or for what the GPU doesn't render.
///
/// It keeps what makes the next render of the same photo fast: the photo
/// reduced for Fit sizes, the stages an edit did not change, on the GPU the
/// photo kept on the device, and how long its last full frames took, which
/// says whether a draft is due ([`Renderer::draft_due`]): the desktop's rule.
/// It belongs to the thread that renders, and one photo at a time. Made by
/// [`Context::renderer`].
///
/// A frame ([`Renderer::render`]) is finished on the GPU and read back as
/// 8-bit RGBA.
///
/// It doesn't run AI Denoise: a recipe with it on renders as if it were off,
/// where an export runs it with the `ai-denoise` feature.
pub struct Renderer {
    preview: PreviewRenderer,
    fit: Drafts,
    region: Drafts,
    /// The image and view of the last full frame, without keeping the image.
    last: Option<(Weak<CameraImage>, View)>,
}

impl Context {
    /// A renderer, to be kept by the thread that renders and used for every
    /// frame of a view.
    ///
    /// With the context's GPU, its first renderer opens the context's own
    /// device (`Gpu::Open`), and each renderer compiles
    /// its shaders as it first needs them.
    pub fn renderer(&self) -> Renderer {
        #[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
        let renderer = Renderer::on(self.gpu_device());
        #[cfg(not(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12")))]
        let renderer = Renderer::on_the_cpu();
        renderer
    }

    /// Renders `image` with `recipe` once, keeping nothing: a thumbnail, a
    /// preview of a photo not being edited. A frame of up to a megapixel
    /// renders on the CPU, with or without the context's GPU; a larger one on
    /// a new renderer on the GPU. A renderer on the GPU compiles its shaders
    /// for its first frame, which costs more than the CPU's frame when that is
    /// small: on a 24 MP photo on a Radeon 780M, 339 ms on the CPU against
    /// 404 ms at 512 pixels, and 1,759 ms against 512 ms in full. An editor,
    /// or an app that renders many thumbnails on one thread, keeps a
    /// [`Renderer`], which renders on the GPU every time.
    pub fn render(
        &self,
        image: &Image,
        recipe: &Recipe,
        view: View,
        cancel: Cancel<'_>,
    ) -> Result<Frame> {
        /// The largest one-off frame the CPU renders, in pixels: about where a
        /// new GPU renderer, its shaders compiled, became the quicker.
        const ON_THE_CPU: u64 = 1_000_000;
        // A recipe the size can't be worked out for is the render's to refuse.
        let small = image
            .size_in(recipe, view)
            .map_or(true, |(w, h)| u64::from(w) * u64::from(h) <= ON_THE_CPU);
        let mut renderer = match small {
            true => Renderer::on_the_cpu(),
            false => self.renderer(),
        };
        renderer.render(image, recipe, view, cancel)
    }
}

impl Renderer {
    /// A renderer on the CPU alone.
    fn on_the_cpu() -> Self {
        Self {
            preview: PreviewRenderer::default(),
            fit: Drafts::default(),
            region: Drafts::default(),
            last: None,
        }
    }

    /// A renderer on `gpu`, or on the CPU without one.
    #[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
    fn on(gpu: Option<crate::gpu::Device>) -> Self {
        let Some(device) = gpu else {
            return Self::on_the_cpu();
        };
        let processor = rawmakase_engine::develop::gpu::Processor::with_device(
            device.device.clone(),
            device.queue.clone(),
            &device.adapter,
        );
        let mut preview = PreviewRenderer::with_processor(processor);
        // No histogram or clipping warnings here: pixels needn't be judged.
        preview.set_judged(false);
        Self {
            preview,
            ..Self::on_the_cpu()
        }
    }
}

impl Renderer {
    /// Whether the next frame of `view` should be preceded by a reduced draft
    /// ([`Renderer::render_draft`]), and its size: while the view already
    /// shown is edited, unless its last full frame was quick, and for the
    /// whole photo only when it is large. A new photo or view goes straight to
    /// its full frame. A whole photo's draft is given as its own size; a
    /// region's as the region's, which it covers at half resolution or less.
    pub fn draft_due(&self, image: &Image, recipe: &Recipe, view: View) -> Option<(u32, u32)> {
        let editing = self.last.as_ref().is_some_and(|(shown, at)| {
            std::ptr::eq(shown.as_ptr(), Arc::as_ptr(image.camera()))
                && match (at, view) {
                    (View::Region(_), View::Region(_)) => true,
                    (at, view) => *at == view,
                }
        });
        // An invalid recipe or view has no draft: its render says why.
        match (view, view.whole_edge().ok()?) {
            (View::Region([_, _, w, h]), _) => self.region.wanted(editing).then_some((w, h)),
            (_, edge) => {
                if !self.fit.wanted(editing) {
                    return None;
                }
                let (w, h) = image.size_at(recipe, edge.unwrap_or(0)).ok()?;
                let reduced = draft_edge(w, h)?;
                image.size_at(recipe, reduced).ok()
            }
        }
    }

    /// Renders the reduced draft of `view`: the whole photo at the draft's
    /// size, or the region at half resolution or less, which the caller
    /// stretches over it. Shown until the full frame comes. A whole photo
    /// small enough to need no draft is rendered at its size, and is no
    /// draft.
    pub fn render_draft(
        &mut self,
        image: &Image,
        recipe: &Recipe,
        view: View,
        cancel: Cancel<'_>,
    ) -> Result<Frame> {
        recipe.validate()?;
        if recipe.0.has_active_filters() {
            return Err(Error::new(
                crate::ErrorKind::Unsupported,
                "Extension filters are not supported by rawmakase-core",
            ));
        }
        let (part, draft) = Part::draft(image, recipe, view)?;
        let (pixels, gpu) = self.pixels(image, recipe, part, cancel)?;
        Ok(Frame::new(pixels, view, draft, gpu))
    }

    /// Renders `view` of `image` with `recipe`. A whole photo takes from a few
    /// milliseconds to a few tenths of a second with its size; the first render
    /// of a photo also reduces it.
    ///
    /// Errors: [`ErrorKind::Invalid`](crate::ErrorKind::Invalid) for a recipe
    /// that does not validate, and
    /// [`ErrorKind::Cancelled`](crate::ErrorKind::Cancelled) once `cancel` is
    /// set, which a caller drops without showing.
    pub fn render(
        &mut self,
        image: &Image,
        recipe: &Recipe,
        view: View,
        cancel: Cancel<'_>,
    ) -> Result<Frame> {
        recipe.validate()?;
        if recipe.0.has_active_filters() {
            return Err(Error::new(
                crate::ErrorKind::Unsupported,
                "Extension filters are not supported by rawmakase-core",
            ));
        }
        let started = Instant::now();
        let (pixels, gpu) = self.pixels(image, recipe, Part::full(view)?, cancel)?;
        self.rendered(image, view, started, gpu);
        Ok(Frame::new(pixels, view, false, gpu))
    }

    /// Renders `view` of `image` with `recipe` into the requested extended or
    /// 16-bit [`RenderOutputSpec`], never through an 8-bit frame or HDR roll-off.
    ///
    /// Development and finishing run on the preview's stages, pyramid and
    /// caches: on the GPU's f32 develop readback when this renderer has a GPU
    /// and the GPU covers the recipe (finishing on the CPU), and on the CPU
    /// otherwise, reporting which in [`RenderedOutput::on_gpu`]. Extension
    /// filters are refused with [`ErrorKind::Unsupported`](crate::ErrorKind::Unsupported)
    /// as in [`Renderer::render`], and `View::Fit(0)` is
    /// [`ErrorKind::Invalid`](crate::ErrorKind::Invalid).
    pub fn render_output(
        &mut self,
        image: &Image,
        recipe: &Recipe,
        view: View,
        spec: RenderOutputSpec,
        cancel: Cancel<'_>,
    ) -> Result<RenderedOutput> {
        recipe.validate()?;
        if recipe.0.has_active_filters() {
            return Err(Error::new(
                crate::ErrorKind::Unsupported,
                "Extension filters are not supported by rawmakase-core",
            ));
        }
        let Part::View { max_edge, region } = Part::full(view)? else {
            unreachable!("a full view is never a region draft")
        };
        let started = Instant::now();
        let (rendered, gpu) = self
            .preview
            .render_extended_srgb(image.camera(), &recipe.0, max_edge, region, cancel)
            .map_err(Error::of)?;
        let (width, height) = (rendered.width, rendered.height);
        self.rendered(image, view, started, gpu);
        Ok(RenderedOutput {
            spec,
            width,
            height,
            on_gpu: gpu,
            samples: encode_output(&rendered, spec),
        })
    }

    /// Records a full frame of `view` started at `started`, which the draft
    /// rule reads.
    fn rendered(&mut self, image: &Image, view: View, started: Instant, gpu: bool) {
        let same_view = self.last.as_ref().is_some_and(|(shown, at)| {
            std::ptr::eq(shown.as_ptr(), Arc::as_ptr(image.camera())) && *at == view
        });
        // A frame read back is finished when it returns; turning it into RGBA
        // is the caller's, and quick.
        let drafts = match view {
            View::Region(_) => &mut self.region,
            View::Full | View::Fit(_) => &mut self.fit,
        };
        if same_view || !gpu {
            drafts.rendered(started.elapsed(), true);
        } else {
            drafts.rendered_cold(started.elapsed(), true);
        }
        self.last = Some((Arc::downgrade(image.camera()), view));
    }

    /// What the engine renders `part` as for `display`: a frame on the GPU,
    /// finished there when the GPU renders it, and otherwise pixels.
    #[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
    fn presented(
        &mut self,
        image: &Image,
        recipe: &Recipe,
        part: Part,
        display: &gpu::Display,
        cancel: Cancel<'_>,
    ) -> Result<Output> {
        let display = Some(display);
        let (camera, recipe) = (image.camera(), &recipe.0);
        match part {
            Part::View { max_edge, region } => self
                .preview
                .render_to(camera, recipe, max_edge, region, cancel, display),
            Part::RegionDraft(region) => self
                .preview
                .render_region_preview_to(camera, recipe, region, cancel, display),
        }
        .map_err(Error::of)
    }

    /// `part` as pixels, and whether the GPU rendered it: finished on the GPU
    /// and read back as 8-bit when it can be, measured several times faster
    /// than its floats read back and finished on the CPU
    /// (`docs/embedding-plan.md`, step 7).
    fn pixels(
        &mut self,
        image: &Image,
        recipe: &Recipe,
        part: Part,
        cancel: Cancel<'_>,
    ) -> Result<(Pixels, bool)> {
        #[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
        if self.preview.gpu().is_some() {
            let display = display(part);
            return match self.presented(image, recipe, part, &display, cancel)? {
                Output::Frame(frame) => {
                    let (width, height, rgba) = frame.pixels.ok_or_else(|| {
                        Error::new(crate::ErrorKind::Other, "The GPU gave back no pixels")
                    })?;
                    Ok((
                        Pixels::Rgba8 {
                            width,
                            height,
                            rgba,
                        },
                        true,
                    ))
                }
                Output::Pixels(rendered, _) => {
                    Ok((Pixels::Float(rendered), self.preview.used_gpu()))
                }
            };
        }
        let (camera, settings) = (image.camera(), &recipe.0);
        let rendered = match part {
            Part::View { max_edge, region } => self
                .preview
                .render(camera, settings, max_edge, region, cancel),
            Part::RegionDraft(region) => self
                .preview
                .render_region_preview(camera, settings, region, cancel),
        }
        .map_err(Error::of)?;
        Ok((Pixels::Float(rendered), self.preview.used_gpu()))
    }
}

/// What of a photo the engine renders for a view.
#[derive(Clone, Copy)]
enum Part {
    /// The whole photo within `max_edge` (0 for full size), or a region at
    /// 100%.
    View {
        max_edge: u32,
        region: Option<[u32; 4]>,
    },
    /// A region's reduced draft.
    RegionDraft([u32; 4]),
}

impl Part {
    fn full(view: View) -> Result<Self> {
        Ok(match (view, view.whole_edge()?) {
            (View::Region(region), _) => Part::View {
                max_edge: 0,
                region: Some(region),
            },
            (_, edge) => Part::View {
                max_edge: edge.unwrap_or(0),
                region: None,
            },
        })
    }

    /// The draft of `view`, and whether it is one: a whole photo small enough
    /// to need none is rendered at its size.
    fn draft(image: &Image, recipe: &Recipe, view: View) -> Result<(Self, bool)> {
        Ok(match (view, view.whole_edge()?) {
            (View::Region(region), _) => (Part::RegionDraft(region), true),
            (_, edge) => {
                let edge = edge.unwrap_or(0);
                let (w, h) = image.size_at(recipe, edge)?;
                let reduced = draft_edge(w, h);
                let part = Part::View {
                    max_edge: reduced.unwrap_or(edge),
                    region: None,
                };
                (part, reduced.is_some())
            }
        })
    }
}

/// How a frame of `part` is finished on the GPU: with no overlay or monitor
/// profile, read back as 8-bit RGBA.
#[cfg(any(feature = "gpu-metal", feature = "gpu-vulkan", feature = "gpu-dx12"))]
fn display(part: Part) -> gpu::Display {
    gpu::Display {
        slot: match part {
            Part::View { region: None, .. } => gpu::Slot::Whole,
            _ => gpu::Slot::Region,
        },
        clipping: rawmakase_model::rendered::ClipOverlay::NONE,
        monitor: None,
        navigator: None,
        thumbnail: None,
        scope: None,
        samples: false,
        pixels: true,
    }
}

impl std::fmt::Debug for Renderer {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Renderer").finish_non_exhaustive()
    }
}

/// The color space and sample layout [`Renderer::render_output`] produces.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[non_exhaustive]
pub enum RenderOutputSpec {
    /// Linear scRGB (IEC 61966-2-2, sRGB primaries at linear light): tightly
    /// packed RGBA as IEEE half-precision bit patterns, alpha 1. Negative and
    /// above-1 linear values are preserved.
    LinearScRgbRgba16Float,
    /// Display P3 (P3 primaries, D65 white, sRGB transfer curve): tightly packed
    /// RGBA as half-precision bit patterns, alpha 1. Negative and above-1
    /// channels are preserved through the signed sRGB transfer encoding.
    DisplayP3Rgba16Float,
    /// Display P3 with the sRGB transfer curve as 3-channel unsigned 16-bit
    /// samples: converted to linear Display P3, clamped to 0–1, then encoded
    /// with the sRGB curve.
    DisplayP3Rgb16,
}

/// Tightly packed samples of a render made by [`Renderer::render_output`].
pub struct RenderedOutput {
    spec: RenderOutputSpec,
    width: u32,
    height: u32,
    on_gpu: bool,
    samples: Vec<u16>,
}

impl RenderedOutput {
    /// The spec the samples were written in.
    pub fn spec(&self) -> RenderOutputSpec {
        self.spec
    }

    /// The output's width in pixels.
    pub fn width(&self) -> u32 {
        self.width
    }

    /// The output's height in pixels.
    pub fn height(&self) -> u32 {
        self.height
    }

    /// Whether the GPU developed the render (`true` when the GPU ran the
    /// develop pass and read its f32 samples back, or ran earlier stages; CPU
    /// finishing and conversion are the CPU's).
    pub fn on_gpu(&self) -> bool {
        self.on_gpu
    }

    /// Channels per pixel: 4 (`RGBA`) for the half-precision specs, 3 (`RGB`)
    /// for [`RenderOutputSpec::DisplayP3Rgb16`]. [`Self::samples16`] has
    /// `width * height * channels()` entries.
    pub fn channels(&self) -> usize {
        match self.spec {
            RenderOutputSpec::LinearScRgbRgba16Float | RenderOutputSpec::DisplayP3Rgba16Float => 4,
            RenderOutputSpec::DisplayP3Rgb16 => 3,
        }
    }

    /// The tightly packed samples, row-major from the top: IEEE 754
    /// half-precision bit patterns for the half specs, unsigned 16-bit levels
    /// for RGB16.
    pub fn samples16(&self) -> &[u16] {
        &self.samples
    }

    /// The samples without a copy.
    pub fn into_samples16(self) -> Vec<u16> {
        self.samples
    }
}

impl std::fmt::Debug for RenderedOutput {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("RenderedOutput")
            .field("spec", &self.spec)
            .field("width", &self.width)
            .field("height", &self.height)
            .field("on_gpu", &self.on_gpu)
            .field("channels", &self.channels())
            .finish_non_exhaustive()
    }
}

fn encode_output(r: &Rendered, spec: RenderOutputSpec) -> Vec<u16> {
    let pixels = &r.pixels;
    match spec {
        RenderOutputSpec::LinearScRgbRgba16Float => {
            let alpha = f16::from_f32(1.0).to_bits();
            let mut out = vec![alpha; pixels.len() * 4];
            out.par_chunks_mut(4 * 4096)
                .zip(pixels.par_chunks(4096))
                .for_each(|(out, chunk)| {
                    for (o, p) in out.as_chunks_mut::<4>().0.iter_mut().zip(chunk) {
                        let lin = p.map(srgb_decode);
                        o[0] = f16::from_f32(lin[0]).to_bits();
                        o[1] = f16::from_f32(lin[1]).to_bits();
                        o[2] = f16::from_f32(lin[2]).to_bits();
                        o[3] = alpha;
                    }
                });
            out
        }
        RenderOutputSpec::DisplayP3Rgba16Float => {
            let m = srgb_to_linear_p3();
            let alpha = f16::from_f32(1.0).to_bits();
            let mut out = vec![alpha; pixels.len() * 4];
            out.par_chunks_mut(4 * 4096)
                .zip(pixels.par_chunks(4096))
                .for_each(|(out, chunk)| {
                    for (o, p) in out.as_chunks_mut::<4>().0.iter_mut().zip(chunk) {
                        let lin_p3 = mul(m, p.map(srgb_decode));
                        let enc = lin_p3.map(srgb_encode);
                        o[0] = f16::from_f32(enc[0]).to_bits();
                        o[1] = f16::from_f32(enc[1]).to_bits();
                        o[2] = f16::from_f32(enc[2]).to_bits();
                        o[3] = alpha;
                    }
                });
            out
        }
        RenderOutputSpec::DisplayP3Rgb16 => {
            let m = srgb_to_linear_p3();
            let mut out = vec![0u16; pixels.len() * 3];
            out.par_chunks_mut(3 * 4096)
                .zip(pixels.par_chunks(4096))
                .for_each(|(out, chunk)| {
                    for (o, p) in out.as_chunks_mut::<3>().0.iter_mut().zip(chunk) {
                        let lin_p3 = mul(m, p.map(srgb_decode));
                        for (o, v) in o.iter_mut().zip(lin_p3) {
                            let enc = srgb_encode(v.clamp(0., 1.)).clamp(0., 1.);
                            *o = (enc * 65535. + 0.5) as u16;
                        }
                    }
                });
            out
        }
    }
}

/// Linear sRGB (D65) to linear Display P3 (D65), computed in f64 from the two
/// spaces' published primaries and their shared D65 white point, without a
/// chromatic adaptation. Display P3 is defined by the sRGB transfer curve.
pub(crate) fn srgb_to_linear_p3() -> [[f32; 3]; 3] {
    static MATRIX: std::sync::OnceLock<[[f32; 3]; 3]> = std::sync::OnceLock::new();
    *MATRIX.get_or_init(|| {
        let m = linear_matrix_between(
            [[0.640, 0.330], [0.300, 0.600], [0.150, 0.060]],
            [[0.680, 0.320], [0.265, 0.690], [0.150, 0.060]],
            [0.3127, 0.3290],
        );
        m.map(|row| row.map(|v| v as f32))
    })
}

fn linear_matrix_between(
    from_xy: [[f64; 2]; 3],
    to_xy: [[f64; 2]; 3],
    white_xy: [f64; 2],
) -> [[f64; 3]; 3] {
    let from_xyz = rgb_to_xyz(from_xy, white_xy);
    let to_xyz = rgb_to_xyz(to_xy, white_xy);
    f64_mul(&f64_inverse(&to_xyz), &from_xyz)
}

fn primary_xyz(p: [f64; 2]) -> [f64; 3] {
    [p[0] / p[1], 1.0, (1.0 - p[0] - p[1]) / p[1]]
}

fn rgb_to_xyz(primaries: [[f64; 2]; 3], white: [f64; 2]) -> [[f64; 3]; 3] {
    let cols = primaries.map(primary_xyz);
    let m: [[f64; 3]; 3] = std::array::from_fn(|r| std::array::from_fn(|c| cols[c][r]));
    let w = primary_xyz(white);
    let inv = f64_inverse(&m);
    let scale: [f64; 3] = std::array::from_fn(|r| (0..3).map(|k| inv[r][k] * w[k]).sum::<f64>());
    std::array::from_fn(|r| std::array::from_fn(|c| m[r][c] * scale[c]))
}

fn f64_mul(a: &[[f64; 3]; 3], b: &[[f64; 3]; 3]) -> [[f64; 3]; 3] {
    std::array::from_fn(|i| std::array::from_fn(|j| (0..3).map(|k| a[i][k] * b[k][j]).sum()))
}

fn f64_inverse(m: &[[f64; 3]; 3]) -> [[f64; 3]; 3] {
    let cross = |a: [f64; 3], b: [f64; 3]| -> [f64; 3] {
        [
            a[1] * b[2] - a[2] * b[1],
            a[2] * b[0] - a[0] * b[2],
            a[0] * b[1] - a[1] * b[0],
        ]
    };
    let [a, b, c] = *m;
    let x = cross(b, c);
    let y = cross(c, a);
    let z = cross(a, b);
    let d = a[0] * x[0] + a[1] * x[1] + a[2] * x[2];
    std::array::from_fn(|r| [x[r] / d, y[r] / d, z[r] / d])
}

#[cfg(test)]
mod tests {
    use super::*;
    use rawmakase_model::color::inverse;

    fn f16_at(samples: &[u16], pixel: usize, channel: usize) -> f32 {
        f16::from_bits(samples[pixel * 4 + channel]).to_f32()
    }

    #[test]
    fn display_p3_matrix_keeps_d65_white_and_round_trips_srgb() {
        let m = srgb_to_linear_p3();
        let white = mul(m, [1., 1., 1.]);
        for c in white {
            assert!((c - 1.0).abs() < 1e-6, "white mapped to {white:?}");
        }

        // The f64 chromaticity construction maps Display P3 primaries to their
        // published (x, y) and D65 white to its (x, y), with Y(white) = 1.
        let p3_xy = [[0.680, 0.320], [0.265, 0.690], [0.150, 0.060]];
        let d65 = [0.3127, 0.3290];
        let p3_xyz = rgb_to_xyz(p3_xy, d65);
        let srgb_xyz = rgb_to_xyz([[0.640, 0.330], [0.300, 0.600], [0.150, 0.060]], d65);
        let xyz_white_p3 = f64_mul_vec(&p3_xyz, [1.0, 1.0, 1.0]);
        let xyz_white_srgb = f64_mul_vec(&srgb_xyz, [1.0, 1.0, 1.0]);
        let xy_of = |v: [f64; 3]| {
            let s = v[0] + v[1] + v[2];
            [v[0] / s, v[1] / s]
        };
        assert!((xy_of(xyz_white_p3)[0] - d65[0]).abs() < 1e-12);
        assert!((xy_of(xyz_white_p3)[1] - d65[1]).abs() < 1e-12);
        for c in 0..3 {
            assert!((xyz_white_p3[c] - xyz_white_srgb[c]).abs() < 1e-12);
            let col = [p3_xyz[0][c], p3_xyz[1][c], p3_xyz[2][c]];
            let chrom = xy_of(col);
            assert!((chrom[0] - p3_xy[c][0]).abs() < 1e-12);
            assert!((chrom[1] - p3_xy[c][1]).abs() < 1e-12);
        }

        // Inverse matrix and round trip in linear light.
        let p3_to_srgb = f64_to_f32(&linear_matrix_between(
            p3_xy,
            [[0.640, 0.330], [0.300, 0.600], [0.150, 0.060]],
            d65,
        ));
        let inv_f32 = inverse(m);
        for src in [
            [1.0, 0.0, 0.0],
            [0.0, 1.0, 0.0],
            [0.0, 0.0, 1.0],
            [0.18, 0.18, 0.18],
            [0.7, 0.3, 0.05],
            [1.5, 0.4, 2.0],
            [-0.05, 0.4, 0.3],
        ] {
            let p3 = mul(m, src);
            let back = mul(p3_to_srgb, p3);
            for c in 0..3 {
                assert!(
                    (back[c] - src[c]).abs() < 1e-5,
                    "{src:?} -> {p3:?} -> {back:?}"
                );
            }
            let back2 = mul(inv_f32, p3);
            for c in 0..3 {
                assert!(
                    (back2[c] - src[c]).abs() < 2e-6,
                    "f32 inverse {src:?} -> {back2:?}"
                );
            }
        }

        // sRGB red is well inside Display P3 (every P3 channel positive, below 1),
        // while a color only Display P3 can hold has negative linear sRGB.
        let srgb_red_in_p3 = mul(m, [1.0, 0.0, 0.0]);
        assert!(
            srgb_red_in_p3.iter().all(|c| *c > 0. && *c < 1.0),
            "{srgb_red_in_p3:?}"
        );
        // Published linear sRGB -> Display P3 red column (~0.822462, 0.033199, 0.017087).
        assert!(
            (srgb_red_in_p3[0] - 0.822462).abs() < 1e-4,
            "{srgb_red_in_p3:?}"
        );
    }

    fn f64_mul_vec(m: &[[f64; 3]; 3], v: [f64; 3]) -> [f64; 3] {
        m.map(|row| row[0] * v[0] + row[1] * v[1] + row[2] * v[2])
    }

    fn f64_to_f32(m: &[[f64; 3]; 3]) -> [[f32; 3]; 3] {
        m.map(|row| row.map(|v| v as f32))
    }

    #[test]
    fn scrgb_half_bits_preserve_negative_four_and_alpha() {
        let encoded = Rendered {
            width: 2,
            height: 1,
            pixels: vec![
                [srgb_encode(4.0), srgb_encode(-0.5), srgb_encode(0.0)],
                [srgb_encode(-1.25), srgb_encode(2.5), srgb_encode(1.0)],
            ],
        };
        let out = encode_output(&encoded, RenderOutputSpec::LinearScRgbRgba16Float);
        assert_eq!(out.len(), 8);
        assert_eq!(f16_at(&out, 0, 0), 4.0);
        assert_eq!(f16_at(&out, 0, 1), -0.5);
        assert_eq!(f16_at(&out, 0, 2), 0.0);
        assert_eq!(f16_at(&out, 1, 0), -1.25);
        assert_eq!(f16_at(&out, 1, 1), 2.5);
        assert_eq!(f16_at(&out, 1, 2), 1.0);
        let alpha_bits = f16::from_f32(1.0).to_bits();
        assert_eq!(out[3], alpha_bits);
        assert_eq!(out[7], alpha_bits);
        assert_eq!(alpha_bits, 0x3C00);
    }

    #[test]
    fn p3_half_and_rgb16_specs_convert_and_bound_as_specified() {
        let d65 = [0.3127, 0.3290];
        let p3_xy = [[0.680, 0.320], [0.265, 0.690], [0.150, 0.060]];
        let p3_to_srgb = f64_to_f32(&linear_matrix_between(
            p3_xy,
            [[0.640, 0.330], [0.300, 0.600], [0.150, 0.060]],
            d65,
        ));
        let linear_p3 = [
            [-0.2, 0.4, 0.3],
            [4.0, 1.5, 0.25],
            [0.0, 0.0, 0.0],
            [1.0, 1.0, 1.0],
        ];
        let lin_srgb = linear_p3.map(|p| mul(p3_to_srgb, p));
        let encoded = Rendered {
            width: 2,
            height: 2,
            pixels: lin_srgb.map(|p| p.map(srgb_encode)).to_vec(),
        };

        let half_out = encode_output(&encoded, RenderOutputSpec::DisplayP3Rgba16Float);
        assert_eq!(half_out.len(), 16);
        for (i, target) in linear_p3.iter().enumerate() {
            assert_eq!(half_out[i * 4 + 3], 0x3C00);
            for (c, &t) in target.iter().enumerate() {
                let decoded = srgb_decode(f16_at(&half_out, i, c));
                let tol = 2e-3 * t.abs().max(1.0);
                assert!(
                    (decoded - t).abs() < tol,
                    "pixel {i} ch {c}: decoded P3 {decoded} vs target {t}"
                );
            }
        }
        // Negative P3 linear encodes to a negative half sample, and >1 linear
        // stays >1 after transfer encoding.
        assert!(f16_at(&half_out, 0, 0) < 0.0);
        assert!(f16_at(&half_out, 1, 0) > 1.0);

        let rgb16 = encode_output(&encoded, RenderOutputSpec::DisplayP3Rgb16);
        assert_eq!(rgb16.len(), 12);
        for (i, target) in linear_p3.iter().enumerate() {
            for (c, &t) in target.iter().enumerate() {
                let expected = (srgb_encode(t.clamp(0., 1.)).clamp(0., 1.) * 65535. + 0.5) as u16;
                assert!(
                    (i32::from(rgb16[i * 3 + c]) - i32::from(expected)).abs() <= 2,
                    "rgb16 pixel {i} ch {c}: {} vs {expected}",
                    rgb16[i * 3 + c]
                );
            }
        }
        assert_eq!(&rgb16[6..9], &[0, 0, 0]);
        assert_eq!(&rgb16[9..12], &[65535, 65535, 65535]);
    }
}
