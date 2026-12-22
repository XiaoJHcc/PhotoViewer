use std::cell::RefCell;
use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

pub const PV_STATUS_OK: i32 = 0;
pub const PV_STATUS_CANCELLED: i32 = 1;
pub const PV_STATUS_INVALID_ARGUMENT: i32 = 2;
pub const PV_STATUS_INVALID_HANDLE: i32 = 3;
pub const PV_STATUS_INVALID: i32 = 4;
pub const PV_STATUS_UNSUPPORTED: i32 = 5;
pub const PV_STATUS_MISSING: i32 = 6;
pub const PV_STATUS_CHANGED: i32 = 7;
pub const PV_STATUS_EXISTS: i32 = 8;
pub const PV_STATUS_NOT_OPEN: i32 = 9;
pub const PV_STATUS_PANIC: i32 = 10;
pub const PV_STATUS_ERROR: i32 = 11;

pub const PV_ERROR_KIND_NONE: i32 = 0;
pub const PV_ERROR_KIND_CANCELLED: i32 = 1;
pub const PV_ERROR_KIND_UNSUPPORTED: i32 = 2;
pub const PV_ERROR_KIND_MISSING_FILE: i32 = 3;
pub const PV_ERROR_KIND_MISSING_PROFILE: i32 = 4;
pub const PV_ERROR_KIND_MISSING_RASTER: i32 = 5;
pub const PV_ERROR_KIND_MISSING_MODEL: i32 = 6;
pub const PV_ERROR_KIND_MISSING: i32 = 7;
pub const PV_ERROR_KIND_CHANGED: i32 = 8;
pub const PV_ERROR_KIND_EXISTS: i32 = 9;
pub const PV_ERROR_KIND_INVALID: i32 = 10;
pub const PV_ERROR_KIND_NOT_OPEN: i32 = 11;
pub const PV_ERROR_KIND_OTHER: i32 = 12;
pub const PV_ERROR_KIND_INVALID_ARGUMENT: i32 = 13;
pub const PV_ERROR_KIND_INVALID_HANDLE: i32 = 14;
pub const PV_ERROR_KIND_PANIC: i32 = 15;

#[derive(Debug, Clone)]
pub struct PvFailure {
    pub status: i32,
    pub kind: i32,
    pub message: String,
}

pub type PvResult<T = ()> = std::result::Result<T, PvFailure>;

impl PvFailure {
    pub fn new(status: i32, kind: i32, message: impl Into<String>) -> Self {
        Self {
            status,
            kind,
            message: message.into(),
        }
    }

    pub fn invalid_argument(message: impl Into<String>) -> Self {
        Self::new(
            PV_STATUS_INVALID_ARGUMENT,
            PV_ERROR_KIND_INVALID_ARGUMENT,
            message,
        )
    }

    pub fn invalid_handle(message: impl Into<String>) -> Self {
        Self::new(
            PV_STATUS_INVALID_HANDLE,
            PV_ERROR_KIND_INVALID_HANDLE,
            message,
        )
    }

    pub fn cancelled(message: impl Into<String>) -> Self {
        Self::new(PV_STATUS_CANCELLED, PV_ERROR_KIND_CANCELLED, message)
    }

    pub fn unsupported(message: impl Into<String>) -> Self {
        Self::new(PV_STATUS_UNSUPPORTED, PV_ERROR_KIND_UNSUPPORTED, message)
    }

    pub fn from_core(error: &rawmakase_core::Error) -> Self {
        use rawmakase_core::{ErrorKind, Missing};
        let message = format!("{error:#}");
        let (status, kind) = match error.kind() {
            ErrorKind::Cancelled => (PV_STATUS_CANCELLED, PV_ERROR_KIND_CANCELLED),
            ErrorKind::Unsupported => (PV_STATUS_UNSUPPORTED, PV_ERROR_KIND_UNSUPPORTED),
            ErrorKind::Missing(what) => {
                let kind = match what {
                    Missing::File => PV_ERROR_KIND_MISSING_FILE,
                    Missing::Profile => PV_ERROR_KIND_MISSING_PROFILE,
                    Missing::Raster => PV_ERROR_KIND_MISSING_RASTER,
                    Missing::Model => PV_ERROR_KIND_MISSING_MODEL,
                    _ => PV_ERROR_KIND_MISSING,
                };
                (PV_STATUS_MISSING, kind)
            }
            ErrorKind::Changed => (PV_STATUS_CHANGED, PV_ERROR_KIND_CHANGED),
            ErrorKind::Exists => (PV_STATUS_EXISTS, PV_ERROR_KIND_EXISTS),
            ErrorKind::Invalid => (PV_STATUS_INVALID, PV_ERROR_KIND_INVALID),
            ErrorKind::NotOpen => (PV_STATUS_NOT_OPEN, PV_ERROR_KIND_NOT_OPEN),
            _ => (PV_STATUS_ERROR, PV_ERROR_KIND_OTHER),
        };
        Self::new(status, kind, message)
    }
}

impl From<rawmakase_core::Error> for PvFailure {
    fn from(error: rawmakase_core::Error) -> Self {
        Self::from_core(&error)
    }
}

struct LastError {
    status: i32,
    kind: i32,
    message: CString,
}

impl Default for LastError {
    fn default() -> Self {
        Self {
            status: PV_STATUS_OK,
            kind: PV_ERROR_KIND_NONE,
            message: CString::default(),
        }
    }
}

thread_local! {
    static LAST_ERROR: RefCell<LastError> = RefCell::new(LastError::default());
}

pub(crate) fn clean_cstring(message: &str) -> CString {
    let bytes: Vec<u8> = message
        .as_bytes()
        .iter()
        .map(|&b| if b == 0 { b' ' } else { b })
        .collect();
    CString::new(bytes).unwrap_or_default()
}

fn store_last_error(failure: &PvFailure) {
    LAST_ERROR.with(|slot| {
        if let Ok(mut current) = slot.try_borrow_mut() {
            *current = LastError {
                status: failure.status,
                kind: failure.kind,
                message: clean_cstring(&failure.message),
            };
        }
    });
}

fn clear_last_error() {
    LAST_ERROR.with(|slot| {
        if let Ok(mut current) = slot.try_borrow_mut() {
            *current = LastError::default();
        }
    });
}

fn panic_message(payload: Box<dyn std::any::Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_owned()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "unknown panic payload".to_owned()
    }
}

fn record_panic(payload: Box<dyn std::any::Any + Send>) {
    let failure = PvFailure::new(
        PV_STATUS_PANIC,
        PV_ERROR_KIND_PANIC,
        format!("panic caught at C ABI boundary: {}", panic_message(payload)),
    );
    store_last_error(&failure);
}

pub fn ffi_status<F>(f: F) -> i32
where
    F: FnOnce() -> PvResult,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => {
            clear_last_error();
            PV_STATUS_OK
        }
        Ok(Err(failure)) => {
            store_last_error(&failure);
            failure.status
        }
        Err(payload) => {
            record_panic(payload);
            PV_STATUS_PANIC
        }
    }
}

pub fn ffi_value<T, F>(fallback: T, f: F) -> T
where
    F: FnOnce() -> T,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(value) => value,
        Err(payload) => {
            record_panic(payload);
            fallback
        }
    }
}

pub fn last_error_status() -> i32 {
    LAST_ERROR.with(|slot| {
        slot.try_borrow()
            .map(|e| e.status)
            .unwrap_or(PV_STATUS_ERROR)
    })
}

pub fn last_error_kind() -> i32 {
    LAST_ERROR.with(|slot| {
        slot.try_borrow()
            .map(|e| e.kind)
            .unwrap_or(PV_ERROR_KIND_OTHER)
    })
}

pub fn last_error_message_ptr() -> *const c_char {
    LAST_ERROR.with(|slot| match slot.try_borrow() {
        Ok(e) => e.message.as_ptr(),
        Err(_) => c"last error unavailable".as_ptr(),
    })
}

pub fn last_error_message_len() -> usize {
    LAST_ERROR.with(|slot| {
        slot.try_borrow()
            .map(|e| e.message.as_bytes().len())
            .unwrap_or(0)
    })
}

pub fn status_name(status: i32) -> &'static CStr {
    match status {
        PV_STATUS_OK => c"ok",
        PV_STATUS_CANCELLED => c"cancelled",
        PV_STATUS_INVALID_ARGUMENT => c"invalid_argument",
        PV_STATUS_INVALID_HANDLE => c"invalid_handle",
        PV_STATUS_INVALID => c"invalid",
        PV_STATUS_UNSUPPORTED => c"unsupported",
        PV_STATUS_MISSING => c"missing",
        PV_STATUS_CHANGED => c"changed",
        PV_STATUS_EXISTS => c"exists",
        PV_STATUS_NOT_OPEN => c"not_open",
        PV_STATUS_PANIC => c"panic",
        PV_STATUS_ERROR => c"error",
        _ => c"unknown",
    }
}

pub unsafe fn read_string(ptr: *const c_char, field: &str) -> PvResult<String> {
    if ptr.is_null() {
        return Err(PvFailure::invalid_argument(format!("{field} is null")));
    }
    let bytes = unsafe { CStr::from_ptr(ptr) }.to_bytes();
    let text = std::str::from_utf8(bytes)
        .map_err(|_| PvFailure::invalid_argument(format!("{field} is not valid UTF-8")))?;
    Ok(text.to_owned())
}

pub unsafe fn read_nonempty_string(ptr: *const c_char, field: &str) -> PvResult<String> {
    let text = unsafe { read_string(ptr, field) }?;
    if text.is_empty() {
        return Err(PvFailure::invalid_argument(format!("{field} is empty")));
    }
    Ok(text)
}

pub fn flag_set(value: i32, field: &str) -> PvResult<bool> {
    match value {
        0 => Ok(false),
        1 => Ok(true),
        _ => Err(PvFailure::invalid_argument(format!(
            "{field} must be 0 or 1, got {value}"
        ))),
    }
}
