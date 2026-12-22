use crate::status::{PvFailure, PvResult};
use rawmakase_core::Applied;
use std::ffi::{CString, c_char};

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct pv_text {
    pub data: *mut c_char,
    pub len: usize,
}

impl pv_text {
    pub const fn empty() -> Self {
        Self {
            data: std::ptr::null_mut(),
            len: 0,
        }
    }

    pub fn from_string(text: String) -> Self {
        let cstring = crate::status::clean_cstring(&text);
        let len = cstring.as_bytes().len();
        let data = cstring.into_raw();
        Self { data, len }
    }
}

pub unsafe fn free_text(out: *mut pv_text) -> PvResult<()> {
    if out.is_null() {
        return Err(PvFailure::invalid_argument("pv_text pointer is null"));
    }
    let item = unsafe { out.read() };
    if item.data.is_null() {
        return Err(PvFailure::invalid_argument(
            "text data is null or pv_text was already freed",
        ));
    }
    drop(unsafe { CString::from_raw(item.data) });
    unsafe { out.write(pv_text::empty()) };
    Ok(())
}

fn json_escape_into(value: &str, out: &mut String) {
    out.push('"');
    for ch in value.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            '\u{08}' => out.push_str("\\b"),
            '\u{0c}' => out.push_str("\\f"),
            c if (c as u32) < 0x20 => {
                out.push_str(&format!("\\u{:04x}", c as u32));
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

fn json_string_array_into(values: &[String], out: &mut String) {
    out.push('[');
    for (i, value) in values.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        json_escape_into(value, out);
    }
    out.push(']');
}

pub fn apply_info_json(applied: &Applied) -> String {
    let mut out = String::with_capacity(64);
    out.push_str("{\"skipped\":");
    json_string_array_into(&applied.skipped, &mut out);
    out.push_str(",\"warnings\":");
    json_string_array_into(&applied.warnings, &mut out);
    out.push_str(",\"substitute\":");
    match &applied.substitute {
        Some(name) => json_escape_into(name, &mut out),
        None => out.push_str("null"),
    }
    out.push('}');
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn json_helpers_escape_quotes_backslashes_and_controls() {
        let mut out = String::new();
        json_escape_into("a\"b\\c\n\x01中", &mut out);
        assert_eq!(out, "\"a\\\"b\\\\c\\n\\u0001中\"");

        let mut array = String::new();
        json_string_array_into(&["one".to_owned(), "two".to_owned()], &mut array);
        assert_eq!(array, "[\"one\",\"two\"]");
    }
}
