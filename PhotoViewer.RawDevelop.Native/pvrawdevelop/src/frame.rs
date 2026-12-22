use crate::status::{PvFailure, PvResult};
use rawmakase_core::View;
use std::ffi::c_void;

pub const PV_SAMPLE_U8: u32 = 0;
pub const PV_SAMPLE_U16: u32 = 1;
pub const PV_SAMPLE_F16_BITS: u32 = 2;

pub const PV_FRAME_FLAG_ON_GPU: u32 = 1;

pub const PV_VIEW_FIT: i32 = 0;
pub const PV_VIEW_FULL: i32 = 1;
pub const PV_VIEW_REGION: i32 = 2;

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct pv_frame {
    pub data: *mut c_void,
    pub width: u32,
    pub height: u32,
    pub channels: u32,
    pub sample_format: u32,
    pub len: u64,
    pub capacity: u64,
    pub flags: u32,
}

impl pv_frame {
    pub const fn empty() -> Self {
        Self {
            data: std::ptr::null_mut(),
            width: 0,
            height: 0,
            channels: 0,
            sample_format: 0,
            len: 0,
            capacity: 0,
            flags: 0,
        }
    }

    pub fn from_u16(
        samples: Vec<u16>,
        width: u32,
        height: u32,
        channels: u32,
        sample_format: u32,
        flags: u32,
    ) -> PvResult<Self> {
        if sample_format != PV_SAMPLE_U16 && sample_format != PV_SAMPLE_F16_BITS {
            return Err(PvFailure::invalid_argument(
                "16-bit frame must use PV_SAMPLE_U16 or PV_SAMPLE_F16_BITS",
            ));
        }
        let expected = u64::from(width)
            .checked_mul(u64::from(height))
            .and_then(|n| n.checked_mul(u64::from(channels)))
            .ok_or_else(|| PvFailure::invalid_argument("frame dimensions overflow"))?;
        if samples.len() as u64 != expected {
            return Err(PvFailure::invalid_argument(format!(
                "frame length {} does not match width*height*channels {expected}",
                samples.len()
            )));
        }
        check_capacity::<u16>(samples.capacity(), samples.len())?;
        let len = samples.len() as u64;
        let capacity = samples.capacity() as u64;
        let (data, _, _) = samples.into_raw_parts();
        Ok(Self {
            data: data.cast::<c_void>(),
            width,
            height,
            channels,
            sample_format,
            len,
            capacity,
            flags,
        })
    }
}

fn check_capacity<T>(capacity: usize, len: usize) -> PvResult<()> {
    if len > capacity {
        return Err(PvFailure::invalid_argument("frame len exceeds capacity"));
    }
    let max_elems = (isize::MAX as usize) / std::mem::size_of::<T>();
    if capacity > max_elems {
        return Err(PvFailure::invalid_argument(
            "frame capacity overflows isize::MAX",
        ));
    }
    Ok(())
}

pub unsafe fn free_frame(out: *mut pv_frame) -> PvResult<()> {
    if out.is_null() {
        return Err(PvFailure::invalid_argument("frame pointer is null"));
    }
    let frame = unsafe { out.read() };
    if frame.data.is_null() {
        return Err(PvFailure::invalid_argument(
            "frame data is null or frame was already freed",
        ));
    }
    let expected = u64::from(frame.width)
        .checked_mul(u64::from(frame.height))
        .and_then(|n| n.checked_mul(u64::from(frame.channels)))
        .ok_or_else(|| PvFailure::invalid_argument("frame dimensions overflow"))?;
    if frame.channels == 0 || expected != frame.len {
        return Err(PvFailure::invalid_argument(
            "frame len does not match width*height*channels",
        ));
    }
    let len = usize::try_from(frame.len)
        .map_err(|_| PvFailure::invalid_argument("frame len does not fit usize"))?;
    let capacity = usize::try_from(frame.capacity)
        .map_err(|_| PvFailure::invalid_argument("frame capacity does not fit usize"))?;

    match frame.sample_format {
        PV_SAMPLE_U8 => {
            check_capacity::<u8>(capacity, len)?;
            drop(unsafe { Vec::from_raw_parts(frame.data.cast::<u8>(), len, capacity) });
        }
        PV_SAMPLE_U16 | PV_SAMPLE_F16_BITS => {
            if (frame.data as usize) % std::mem::align_of::<u16>() != 0 {
                return Err(PvFailure::invalid_argument(
                    "frame data pointer is not aligned to u16",
                ));
            }
            check_capacity::<u16>(capacity, len)?;
            drop(unsafe { Vec::from_raw_parts(frame.data.cast::<u16>(), len, capacity) });
        }
        other => {
            return Err(PvFailure::invalid_argument(format!(
                "unknown frame sample_format {other}"
            )));
        }
    }
    unsafe { out.write(pv_frame::empty()) };
    Ok(())
}

pub fn view_from_raw(kind: i32, a0: u32, a1: u32, a2: u32, a3: u32) -> PvResult<View> {
    match kind {
        PV_VIEW_FIT => {
            if a0 == 0 {
                return Err(PvFailure::invalid_argument(
                    "Fit view long edge (a0) must be greater than 0; use PV_VIEW_FULL for full size",
                ));
            }
            Ok(View::Fit(a0))
        }
        PV_VIEW_FULL => Ok(View::Full),
        PV_VIEW_REGION => {
            if a2 == 0 || a3 == 0 {
                return Err(PvFailure::invalid_argument(
                    "Region view width (a2) and height (a3) must be greater than 0",
                ));
            }
            Ok(View::Region([a0, a1, a2, a3]))
        }
        other => Err(PvFailure::invalid_argument(format!(
            "unknown view kind {other}; expected 0 (Fit), 1 (Full) or 2 (Region)"
        ))),
    }
}
