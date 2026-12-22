use crate::status::{PvFailure, PvResult};
use rawmakase_core::{Context, EditSession, ExportRequest, Image, Photo, Recipe, Renderer};
use std::any::Any;
use std::collections::HashMap;
use std::ffi::c_void;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock, PoisonError};

macro_rules! opaque_handle {
    ($($name:ident),* $(,)?) => {
        $(
            #[repr(C)]
            pub struct $name {
                _private: [u8; 0],
            }
        )*
    };
}

opaque_handle!(
    pv_context,
    pv_photo,
    pv_image,
    pv_renderer,
    pv_export,
    pv_cancel,
);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HandleTag {
    Context,
    Photo,
    Image,
    Renderer,
    Export,
    Cancel,
}

impl HandleTag {
    fn as_str(self) -> &'static str {
        match self {
            Self::Context => "Context",
            Self::Photo => "Photo",
            Self::Image => "Image",
            Self::Renderer => "Renderer",
            Self::Export => "Export",
            Self::Cancel => "Cancel",
        }
    }
}

struct RegistryEntry {
    tag: HandleTag,
    value: Arc<dyn Any + Send + Sync>,
}

static REGISTRY: OnceLock<Mutex<HashMap<usize, RegistryEntry>>> = OnceLock::new();
static NEXT_HANDLE: AtomicUsize = AtomicUsize::new(0x1_0000);

fn registry() -> MutexGuard<'static, HashMap<usize, RegistryEntry>> {
    let mutex = REGISTRY.get_or_init(|| Mutex::new(HashMap::new()));
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

pub fn insert_handle<T: Any + Send + Sync>(tag: HandleTag, value: T) -> *mut c_void {
    let key = NEXT_HANDLE.fetch_add(16, Ordering::Relaxed);
    debug_assert_ne!(key, 0);
    registry().insert(
        key,
        RegistryEntry {
            tag,
            value: Arc::new(value),
        },
    );
    key as *mut c_void
}

pub fn lookup<T: Any + Send + Sync>(handle: *mut c_void, tag: HandleTag) -> PvResult<Arc<T>> {
    if handle.is_null() {
        return Err(PvFailure::invalid_handle(format!(
            "{} handle is null",
            tag.as_str()
        )));
    }
    let key = handle as usize;
    let map = registry();
    let entry = map.get(&key).ok_or_else(|| {
        PvFailure::invalid_handle(format!(
            "unknown or destroyed {} handle {key:#x}",
            tag.as_str()
        ))
    })?;
    if entry.tag != tag {
        return Err(PvFailure::invalid_handle(format!(
            "handle {key:#x} is {}, expected {}",
            entry.tag.as_str(),
            tag.as_str()
        )));
    }
    let value = Arc::clone(&entry.value);
    drop(map);
    value.downcast::<T>().map_err(|_| {
        PvFailure::invalid_handle(format!("handle type mismatch for {}", tag.as_str()))
    })
}

pub fn remove_handle(handle: *mut c_void, tag: HandleTag) -> PvResult<()> {
    if handle.is_null() {
        return Err(PvFailure::invalid_handle(format!(
            "cannot destroy null {} handle",
            tag.as_str()
        )));
    }
    let key = handle as usize;
    let mut map = registry();
    match map.get(&key) {
        Some(entry) if entry.tag != tag => Err(PvFailure::invalid_handle(format!(
            "handle {key:#x} is {}, cannot destroy as {}",
            entry.tag.as_str(),
            tag.as_str()
        ))),
        Some(_) => {
            if let Some(entry) = map.remove(&key) {
                drop(map);
                drop(entry);
            }
            Ok(())
        }
        None => Err(PvFailure::invalid_handle(format!(
            "unknown or already destroyed {} handle {key:#x}",
            tag.as_str()
        ))),
    }
}

pub fn lock_session<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

pub struct ContextInner {
    pub context: Context,
}

pub struct PhotoInner {
    pub context: Context,
    pub photo: Photo,
    pub session: Mutex<EditSession>,
}

impl PhotoInner {
    pub fn snapshot_recipe(&self) -> Recipe {
        lock_session(&self.session).recipe().clone()
    }
}

pub struct ImageInner {
    pub image: Image,
}

pub struct RendererInner {
    pub renderer: Mutex<Renderer>,
}

pub struct CancelInner {
    pub flag: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ExportFormat {
    Jpeg,
    Tiff,
}

impl ExportFormat {
    pub fn from_raw(raw: i32) -> PvResult<Self> {
        match raw {
            0 => Ok(Self::Jpeg),
            1 => Ok(Self::Tiff),
            _ => Err(PvFailure::invalid_argument(format!(
                "export format must be 0 (JPEG) or 1 (TIFF), got {raw}"
            ))),
        }
    }

    pub fn matches_extension(self, path: &PathBuf) -> bool {
        let Some(ext) = path.extension().and_then(|e| e.to_str()) else {
            return false;
        };
        match self {
            Self::Jpeg => ext.eq_ignore_ascii_case("jpg") || ext.eq_ignore_ascii_case("jpeg"),
            Self::Tiff => ext.eq_ignore_ascii_case("tif") || ext.eq_ignore_ascii_case("tiff"),
        }
    }
}

pub struct ExportInner {
    pub request: ExportRequest,
}

pub fn opaque_ptr<T>(handle: *mut T) -> *mut c_void {
    handle.cast::<c_void>()
}
