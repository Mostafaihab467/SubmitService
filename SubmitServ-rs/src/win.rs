//! The little Win32/GDI layer of the window: palette, fonts, drawing and controls.
use std::ptr::{null, null_mut};
use windows_sys::Win32::Foundation::*;
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LoadLibraryW};
use windows_sys::Win32::UI::WindowsAndMessaging::*;

pub fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

/// 0x00RRGGBB as a Windows color.
pub const fn rgb(hex: u32) -> COLORREF {
    ((hex & 0xFF) << 16) | (hex & 0xFF00) | (hex >> 16)
}

/// The colors of Themes/DarkTheme.axaml and LightTheme.axaml.
pub struct Palette {
    pub window: COLORREF,
    pub panel: COLORREF,
    pub border: COLORREF,
    pub text: COLORREF,
    pub label: COLORREF,
    pub input: COLORREF,
    pub input_text: COLORREF,
    pub input_border: COLORREF,
    pub log: COLORREF,
    pub log_text: COLORREF,
    pub window_brush: HBRUSH,
    pub panel_brush: HBRUSH,
    pub input_brush: HBRUSH,
    pub log_brush: HBRUSH,
}

pub const ACCENT: COLORREF = rgb(0x007ACC);
pub const ACCENT_HOVER: COLORREF = rgb(0x1084D7);
pub const ACCENT_PRESSED: COLORREF = rgb(0x005A9E);
pub const GRAY: COLORREF = rgb(0x444444);
pub const GREEN_BUTTON: COLORREF = rgb(0x107C10);
pub const RED_BUTTON: COLORREF = rgb(0xD13438);
pub const WHITE: COLORREF = rgb(0xFFFFFF);
pub const RUNNING: COLORREF = rgb(0x4CAF50);
pub const STOPPED: COLORREF = rgb(0xF44336);
pub const STAT_COLORS: [COLORREF; 5] = [rgb(0x4FC3F7), rgb(0x4CAF50), rgb(0xF44336), rgb(0xFF9800), rgb(0x9C27B0)];

impl Palette {
    pub fn new(dark: bool) -> Palette {
        let c = |d: u32, l: u32| rgb(if dark { d } else { l });
        let (window, panel, input, log) = (c(0x1E1E1E, 0xF5F5F5), c(0x252526, 0xFFFFFF), c(0x2D2D2D, 0xFFFFFF), c(0x1E1E1E, 0xFAFAFA));
        unsafe {
            Palette {
                window,
                panel,
                border: c(0x3E3E3E, 0xE0E0E0),
                text: c(0xE0E0E0, 0x212121),
                label: c(0xCE9178, 0x616161),
                input,
                input_text: c(0xE0E0E0, 0x212121),
                input_border: c(0x3E3E3E, 0xBDBDBD),
                log,
                log_text: c(0x4EC9B0, 0x388E3C),
                window_brush: CreateSolidBrush(window),
                panel_brush: CreateSolidBrush(panel),
                input_brush: CreateSolidBrush(input),
                log_brush: CreateSolidBrush(log),
            }
        }
    }
}

pub fn instance() -> HINSTANCE {
    unsafe { GetModuleHandleW(null()) }
}

pub fn screen_dpi() -> i32 {
    unsafe {
        let dc = GetDC(null_mut());
        let dpi = GetDeviceCaps(dc, LOGPIXELSY as _);
        ReleaseDC(null_mut(), dc);
        dpi.max(96)
    }
}

pub fn font(size: i32, weight: u32, face: &str) -> HFONT {
    let face = wide(face);
    unsafe {
        CreateFontW(-size, 0, 0, 0, weight as _, 0, 0, 0, DEFAULT_CHARSET as _, 0, 0, CLEARTYPE_QUALITY as _, 0, face.as_ptr())
    }
}

pub fn rect(x: i32, y: i32, w: i32, h: i32) -> RECT {
    RECT { left: x, top: y, right: x + w, bottom: y + h }
}

pub fn round_box(dc: HDC, r: RECT, radius: i32, fill: COLORREF, border: COLORREF) {
    unsafe {
        let brush = CreateSolidBrush(fill);
        let pen = CreatePen(PS_SOLID, 1, border);
        let old_brush = SelectObject(dc, brush);
        let old_pen = SelectObject(dc, pen);
        RoundRect(dc, r.left, r.top, r.right, r.bottom, radius * 2, radius * 2);
        SelectObject(dc, old_brush);
        SelectObject(dc, old_pen);
        DeleteObject(brush);
        DeleteObject(pen);
    }
}

pub fn text(dc: HDC, value: &str, mut r: RECT, font: HFONT, color: COLORREF, format: u32) {
    let value: Vec<u16> = value.encode_utf16().collect();
    if value.is_empty() {
        return;
    }
    unsafe {
        let old = SelectObject(dc, font);
        SetBkMode(dc, TRANSPARENT as _);
        SetTextColor(dc, color);
        DrawTextW(dc, value.as_ptr(), value.len() as i32, &mut r, format | DT_NOPREFIX);
        SelectObject(dc, old);
    }
}

/// Paints a window off screen, then copies it, so it does not flicker.
pub fn paint(hwnd: HWND, draw: impl FnOnce(HDC, RECT)) {
    unsafe {
        let mut ps: PAINTSTRUCT = std::mem::zeroed();
        let dc = BeginPaint(hwnd, &mut ps);
        let mut client = rect(0, 0, 0, 0);
        GetClientRect(hwnd, &mut client);
        let memory = CreateCompatibleDC(dc);
        let bitmap = CreateCompatibleBitmap(dc, client.right.max(1), client.bottom.max(1));
        let old = SelectObject(memory, bitmap);
        draw(memory, client);
        BitBlt(dc, 0, 0, client.right, client.bottom, memory, 0, 0, SRCCOPY);
        SelectObject(memory, old);
        DeleteObject(bitmap);
        DeleteDC(memory);
        EndPaint(hwnd, &ps);
    }
}

pub fn register(class: &str, procedure: WNDPROC) {
    let class = wide(class);
    unsafe {
        let info = WNDCLASSW {
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: procedure,
            cbClsExtra: 0,
            cbWndExtra: 0,
            hInstance: instance(),
            hIcon: LoadIconW(instance(), 1 as _),
            hCursor: LoadCursorW(null_mut(), IDC_ARROW),
            hbrBackground: null_mut(),
            lpszMenuName: null(),
            lpszClassName: class.as_ptr(),
        };
        RegisterClassW(&info);
    }
}

#[allow(clippy::too_many_arguments)]
pub fn create(class: &str, title: &str, style: u32, ex: u32, r: RECT, parent: HWND, font: HFONT) -> HWND {
    let (class, title) = (wide(class), wide(title));
    unsafe {
        let hwnd = CreateWindowExW(ex, class.as_ptr(), title.as_ptr(), style, r.left, r.top, r.right - r.left, r.bottom - r.top, parent, null_mut(), instance(), null());
        if !font.is_null() {
            SendMessageW(hwnd, WM_SETFONT, font as usize, 1);
        }
        hwnd
    }
}

pub fn move_to(hwnd: HWND, r: RECT) {
    unsafe {
        MoveWindow(hwnd, r.left, r.top, r.right - r.left, r.bottom - r.top, 1);
    }
}

pub fn get_text(hwnd: HWND) -> String {
    unsafe {
        let length = GetWindowTextLengthW(hwnd);
        let mut buffer = vec![0u16; length as usize + 1];
        let got = GetWindowTextW(hwnd, buffer.as_mut_ptr(), buffer.len() as i32);
        String::from_utf16_lossy(&buffer[..got as usize])
    }
}

pub fn set_text(hwnd: HWND, value: &str) {
    let value = wide(value);
    unsafe {
        SetWindowTextW(hwnd, value.as_ptr());
    }
}

pub fn message_box(owner: HWND, title: &str, body: &str, icon: u32) {
    let (title, body) = (wide(title), wide(body));
    unsafe {
        MessageBoxW(owner, body.as_ptr(), title.as_ptr(), MB_OK | icon);
    }
}

/// A function that only newer Windows has; None on the older ones.
unsafe fn optional(dll: &str, name: &[u8]) -> Option<unsafe extern "system" fn() -> isize> {
    let module = LoadLibraryW(wide(dll).as_ptr());
    if module.is_null() {
        return None;
    }
    GetProcAddress(module, name.as_ptr())
}

/// Dark or light title bar (Windows 10 and later).
pub fn title_bar(hwnd: HWND, dark: bool) {
    type Set = unsafe extern "system" fn(HWND, u32, *const i32, u32) -> i32;
    unsafe {
        if let Some(f) = optional("dwmapi.dll", b"DwmSetWindowAttribute\0") {
            let set: Set = std::mem::transmute(f);
            let value = i32::from(dark);
            set(hwnd, 20, &value, 4);
        }
    }
}

/// Dark or light scroll bars (Windows 10 and later).
pub fn scroll_theme(hwnd: HWND, dark: bool) {
    type Set = unsafe extern "system" fn(HWND, *const u16, *const u16) -> i32;
    unsafe {
        if let Some(f) = optional("uxtheme.dll", b"SetWindowTheme\0") {
            let set: Set = std::mem::transmute(f);
            let name = wide(if dark { "DarkMode_Explorer" } else { "Explorer" });
            set(hwnd, name.as_ptr(), null());
        }
    }
}
