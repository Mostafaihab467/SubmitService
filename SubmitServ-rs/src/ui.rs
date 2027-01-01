//! The window, laid out and colored like MainWindow.axaml and ConfigWindow.axaml of the .NET app.
use crate::config::{clamped, time_of_day, Settings};
use crate::db::Source;
use crate::eta::Client;
use crate::mail;
use crate::pipeline::Worker;
use crate::win::*;
use chrono::Timelike;
use std::cell::{Cell, RefCell};
use std::ptr::{null, null_mut};
use std::rc::Rc;
use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use windows_sys::Win32::Foundation::*;
use windows_sys::Win32::Graphics::Gdi::*;
use windows_sys::Win32::UI::Controls::{SetScrollInfo, DRAWITEMSTRUCT, EM_SCROLLCARET, EM_SETCUEBANNER, EM_SETSEL, ODS_SELECTED, WM_MOUSELEAVE};
use windows_sys::Win32::UI::Input::KeyboardAndMouse::{EnableWindow, SetFocus, TrackMouseEvent, TME_LEAVE, TRACKMOUSEEVENT};
use windows_sys::Win32::UI::Shell::{DefSubclassProc, SetWindowSubclass};
use windows_sys::Win32::UI::WindowsAndMessaging::*;

const TIMER: usize = 1;
const LEFT_WIDTH: i32 = 480;

thread_local! {
    static APP: RefCell<Option<Rc<App>>> = const { RefCell::new(None) };
    /// The button under the mouse.
    static HOVER: Cell<HWND> = const { Cell::new(null_mut()) };
}

fn app() -> Option<Rc<App>> {
    APP.with(|a| a.borrow().clone())
}

#[derive(Clone, Copy, PartialEq)]
enum Action {
    Theme,
    Config,
    Bench,
    Retest,
    CopyBench,
    CloseBench,
    Indexes,
    Copy,
    CloseReport,
    Start(usize),
    Stop(usize),
    Clear(usize),
    One(usize),
    Save,
    Enable,
    Hold,
    Test,
    DialogSave,
    Cancel,
}

/// Fonts in the sizes of the .NET app (96 dpi pixels, scaled to the screen).
struct Fonts {
    title: HFONT,
    heading: HFONT,
    section: HFONT,
    label: HFONT,
    small: HFONT,
    small_bold: HFONT,
    stat_label: HFONT,
    stat: HFONT,
    input: HFONT,
    log: HFONT,
    button: HFONT,
    check: HFONT,
}

/// Something painted on a surface (not a control).
struct Text {
    value: &'static str,
    at: RECT,
    font: HFONT,
    role: Role,
}

#[derive(Clone, Copy)]
enum Role {
    Accent,
    Label,
}

/// A bordered edit box; the control sits inside it with the .NET padding.
struct Field {
    edit: HWND,
    area: RECT,
    multiline: bool,
}

struct Button {
    hwnd: HWND,
    action: Action,
    color: COLORREF,
    at: RECT,
}

/// The fixed content of the left panel or of the Config dialog, in unscrolled coordinates.
#[derive(Default)]
struct Form {
    texts: Vec<Text>,
    fields: Vec<Field>,
    buttons: Vec<Button>,
    height: i32,
}

/// The controls of one worker.
struct Panel {
    worker: Arc<Worker>,
    log: HWND,
    job: HWND,
    batch: HWND,
    clear_events: Cell<usize>,
    /// Start was clicked and Stop was not (a one-batch run does not count).
    running: Cell<bool>,
    /// What is painted: state and statistics.
    painted: RefCell<(bool, [String; 5])>,
    /// Title, state, log and statistics rectangles.
    area: Cell<[RECT; 3]>,
}

struct App {
    main: HWND,
    left: HWND,
    dialog: HWND,
    dpi: i32,
    fonts: Fonts,
    palettes: [Palette; 2],
    dark: Cell<bool>,
    left_form: Form,
    dialog_form: Form,
    scroll: Cell<i32>,
    top_buttons: [Button; 4],
    report: HWND,
    report_text: HWND,
    report_buttons: [Button; 2],
    client: Arc<Client>,
    report_result: Arc<Mutex<Option<String>>>,
    bench: HWND,
    bench_buttons: [Button; 3],
    bench_result: Arc<Mutex<Option<crate::bench::Test>>>,
    bench_test: RefCell<Option<crate::bench::Test>>,
    testing: Cell<bool>,
    credentials: [HWND; 6],
    connection: HWND,
    schedule_area: RECT,
    schedule: RefCell<String>,
    config_fields: [HWND; 8],
    enabled: Cell<bool>,
    hold_accepted: Cell<bool>,
    message: RefCell<(String, bool)>,
    message_area: RECT,
    panels: [Panel; 2],
    settings: RefCell<Settings>,
    /// WinCash daily window is armed.
    armed: Cell<bool>,
    checked: Cell<Instant>,
    counted: Cell<Instant>,
    closing: Cell<Option<Instant>>,
    test_result: Arc<Mutex<Option<Result<(), String>>>>,
    alerting: Cell<bool>,
}

fn in_window(now: u32, start: u32, stop: u32) -> bool {
    if start == stop {
        true
    } else if start < stop {
        now >= start && now < stop
    } else {
        now >= start || now < stop
    }
}

fn now_minutes() -> u32 {
    let now = chrono::Local::now();
    now.hour() * 60 + now.minute()
}

struct Builder<'a> {
    parent: HWND,
    dpi: i32,
    fonts: &'a Fonts,
    form: Form,
}

impl Builder<'_> {
    fn px(&self, v: i32) -> i32 {
        v * self.dpi / 96
    }

    fn area(&self, x: i32, y: i32, w: i32, h: i32) -> RECT {
        rect(self.px(x), self.px(y), self.px(w), self.px(h))
    }

    fn text(&mut self, value: &'static str, x: i32, y: i32, w: i32, h: i32, font: HFONT, role: Role) {
        let at = self.area(x, y, w, h);
        self.form.texts.push(Text { value, at, font, role });
    }

    fn label(&mut self, value: &'static str, x: i32, y: i32, w: i32) {
        self.text(value, x, y, w, 17, self.fonts.label, Role::Label);
    }

    fn field(&mut self, x: i32, y: i32, w: i32, h: i32, style: u32) -> HWND {
        let multiline = style & ES_MULTILINE as u32 != 0;
        let area = self.area(x, y, w, h);
        let edit = create("EDIT", "", WS_CHILD | WS_VISIBLE | WS_TABSTOP | style, 0, area, self.parent, self.fonts.input);
        self.form.fields.push(Field { edit, area, multiline });
        edit
    }

    fn input(&mut self, x: i32, y: i32, w: i32) -> HWND {
        self.field(x, y, w, 32, ES_AUTOHSCROLL as u32)
    }

    #[allow(clippy::too_many_arguments)]
    fn button(&mut self, value: &str, action: Action, x: i32, y: i32, w: i32, h: i32, color: COLORREF) -> HWND {
        let button = make_button(self.parent, value, action, self.area(x, y, w, h), color, self.fonts.button);
        let hwnd = button.hwnd;
        self.form.buttons.push(button);
        hwnd
    }
}

fn make_button(parent: HWND, value: &str, action: Action, at: RECT, color: COLORREF, font: HFONT) -> Button {
    let hwnd = create("BUTTON", value, WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_OWNERDRAW as u32, 0, at, parent, font);
    unsafe {
        SetWindowSubclass(hwnd, Some(hover_proc), 1, 0);
    }
    Button { hwnd, action, color, at }
}

/// Places the controls of a form, shifted by the scroll position.
fn place(form: &Form, dpi: i32, scroll: i32) {
    for f in &form.fields {
        let pad = 8 * dpi / 96;
        let mut r = rect(f.area.left + pad, f.area.top - scroll, f.area.right - f.area.left - 2 * pad, 0);
        if f.multiline {
            r.top += pad;
            r.bottom = f.area.bottom - scroll - pad;
        } else {
            let height = 16 * dpi / 96;
            r.top += (f.area.bottom - f.area.top - height) / 2;
            r.bottom = r.top + height;
        }
        move_to(f.edit, r);
    }
    for b in &form.buttons {
        move_to(b.hwnd, rect(b.at.left, b.at.top - scroll, b.at.right - b.at.left, b.at.bottom - b.at.top));
    }
}

/// Paints the labels and the input borders of a form.
fn paint_form(dc: HDC, form: &Form, p: &Palette, dpi: i32, scroll: i32) {
    let shift = |r: RECT| RECT { left: r.left, top: r.top - scroll, right: r.right, bottom: r.bottom - scroll };
    for f in &form.fields {
        round_box(dc, shift(f.area), 3 * dpi / 96, p.input, p.input_border);
    }
    for t in &form.texts {
        let color = match t.role {
            Role::Accent => ACCENT,
            Role::Label => p.label,
        };
        text(dc, t.value, shift(t.at), t.font, color, DT_LEFT | DT_WORDBREAK);
    }
}

unsafe extern "system" fn hover_proc(hwnd: HWND, message: u32, w: WPARAM, l: LPARAM, _id: usize, _data: usize) -> LRESULT {
    if message == WM_MOUSEMOVE && HOVER.get() != hwnd {
        HOVER.set(hwnd);
        let mut track = TRACKMOUSEEVENT { cbSize: std::mem::size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: hwnd, dwHoverTime: 0 };
        TrackMouseEvent(&mut track);
        InvalidateRect(hwnd, null(), 0);
    } else if message == WM_MOUSELEAVE {
        HOVER.set(null_mut());
        InvalidateRect(hwnd, null(), 0);
    } else if message == WM_SETCURSOR {
        SetCursor(LoadCursorW(null_mut(), IDC_HAND));
        return 1;
    }
    DefSubclassProc(hwnd, message, w, l)
}

impl App {
    fn px(&self, v: i32) -> i32 {
        v * self.dpi / 96
    }

    fn palette(&self) -> &Palette {
        &self.palettes[usize::from(!self.dark.get())]
    }

    fn redraw(&self, hwnd: HWND) {
        unsafe {
            RedrawWindow(hwnd, null(), null_mut(), RDW_INVALIDATE | RDW_ALLCHILDREN);
        }
    }

    fn button_at(&self, hwnd: HWND) -> Option<&Button> {
        self.top_buttons.iter().chain(&self.left_form.buttons).chain(&self.dialog_form.buttons).chain(&self.report_buttons).chain(&self.bench_buttons).find(|b| b.hwnd == hwnd)
    }

    fn apply_theme(&self) {
        let dark = self.dark.get();
        for hwnd in [self.main, self.dialog, self.report, self.bench] {
            title_bar(hwnd, dark);
        }
        for hwnd in [self.left, self.panels[0].log, self.panels[1].log, self.connection, self.report_text] {
            scroll_theme(hwnd, dark);
        }
        set_text(self.top_buttons[0].hwnd, if dark { "☀  Light Mode" } else { "🌙  Dark Mode" });
        for hwnd in [self.main, self.dialog, self.report, self.bench] {
            self.redraw(hwnd);
        }
    }

    // ---- painting

    fn draw_button(&self, item: &DRAWITEMSTRUCT) {
        let Some(button) = self.button_at(item.hwndItem) else { return };
        let p = self.palette();
        let on_window = matches!(button.action, Action::Theme | Action::Config | Action::Bench | Action::Indexes | Action::Copy | Action::CloseReport | Action::Retest | Action::CopyBench | Action::CloseBench);
        let parent_color = if on_window { p.window } else { p.panel };
        unsafe {
            let brush = CreateSolidBrush(parent_color);
            FillRect(item.hDC, &item.rcItem, brush);
            DeleteObject(brush);
        }
        if button.action == Action::Enable || button.action == Action::Hold {
            let size = self.px(18);
            let top = (item.rcItem.bottom - size) / 2;
            let (on, caption) = if button.action == Action::Enable {
                (self.enabled.get(), "Enable email alerts")
            } else {
                (self.hold_accepted.get(), "Hold receipts ETA already accepted")
            };
            let box_area = rect(0, top, size, size);
            round_box(item.hDC, box_area, self.px(3), if on { ACCENT } else { p.input }, if on { ACCENT } else { p.input_border });
            if on {
                text(item.hDC, "✓", box_area, self.fonts.button, WHITE, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            }
            let label = RECT { left: size + self.px(8), ..item.rcItem };
            text(item.hDC, caption, label, self.fonts.check, p.text, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            return;
        }
        let color = if item.itemState & ODS_SELECTED != 0 {
            ACCENT_PRESSED
        } else if HOVER.get() == item.hwndItem {
            ACCENT_HOVER
        } else {
            button.color
        };
        round_box(item.hDC, item.rcItem, self.px(3), color, color);
        text(item.hDC, &get_text(item.hwndItem), item.rcItem, self.fonts.button, WHITE, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
    }

    fn paint_main(&self, dc: HDC, client: RECT) {
        let p = self.palette();
        unsafe {
            FillRect(dc, &client, p.window_brush);
        }
        let px = |v| self.px(v);
        text(dc, "Submit Service", rect(px(16), px(16), px(300), px(32)), self.fonts.title, ACCENT, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
        // the two panels
        let top = px(60);
        round_box(dc, rect(px(16), top, px(LEFT_WIDTH), client.bottom - top - px(16)), px(8), p.panel, p.border);
        let right = px(16 + LEFT_WIDTH + 20);
        round_box(dc, rect(right, top, client.right - right - px(16), client.bottom - top - px(16)), px(8), p.panel, p.border);
        for panel in &self.panels {
            let [header, log, stats] = panel.area.get();
            let name = panel.worker.source.name();
            let painted = panel.painted.borrow();
            text(dc, &format!("{name} - Service Log"), header, self.fonts.section, ACCENT, DT_LEFT | DT_SINGLELINE);
            let (state, color) = if painted.0 { ("Running", RUNNING) } else { ("Stopped", STOPPED) };
            text(dc, state, header, self.fonts.label, color, DT_RIGHT | DT_SINGLELINE);
            round_box(dc, log, px(3), p.log, p.input_border);
            round_box(dc, stats, px(6), p.input, p.border);
            let inner = rect(stats.left + px(12), stats.top + px(10), stats.right - stats.left - px(24), px(18));
            text(dc, &format!("📊 {name} - Submission Statistics"), inner, self.fonts.label, ACCENT, DT_LEFT | DT_SINGLELINE);
            let column = (inner.right - inner.left) / 5;
            for (i, title) in ["Total", "✓ Accepted", "✗ Rejected", "⚠ Failed", "⚡ Rate/s"].iter().enumerate() {
                let x = inner.left + i as i32 * column;
                text(dc, title, rect(x, stats.top + px(34), column, px(15)), self.fonts.stat_label, p.label, DT_CENTER | DT_SINGLELINE);
                text(dc, &painted.1[i], rect(x, stats.top + px(49), column, px(28)), self.fonts.stat, STAT_COLORS[i], DT_CENTER | DT_SINGLELINE);
            }
        }
    }

    fn paint_left(&self, dc: HDC, client: RECT) {
        let p = self.palette();
        unsafe {
            FillRect(dc, &client, p.panel_brush);
        }
        let scroll = self.scroll.get();
        paint_form(dc, &self.left_form, p, self.dpi, scroll);
        let mut schedule = self.schedule_area;
        schedule.top -= scroll;
        schedule.bottom -= scroll;
        text(dc, &self.schedule.borrow(), schedule, self.fonts.small, p.label, DT_LEFT | DT_WORDBREAK);
    }

    fn paint_dialog(&self, dc: HDC, client: RECT) {
        let p = self.palette();
        unsafe {
            FillRect(dc, &client, p.window_brush);
        }
        let px = |v| self.px(v);
        round_box(dc, rect(px(12), px(12), client.right - px(24), client.bottom - px(24)), px(8), p.panel, p.border);
        paint_form(dc, &self.dialog_form, p, self.dpi, 0);
        let message = self.message.borrow();
        let color = if message.1 { STOPPED } else { RUNNING };
        text(dc, &message.0, self.message_area, self.fonts.small, color, DT_LEFT | DT_WORDBREAK);
    }

    // ---- layout

    fn layout(&self) {
        let mut client = rect(0, 0, 0, 0);
        unsafe {
            GetClientRect(self.main, &mut client);
        }
        if client.right == 0 {
            return;
        }
        let px = |v| self.px(v);
        let (w, h) = (client.right, client.bottom);
        move_to(self.top_buttons[0].hwnd, rect(w - px(16 + 130), px(16), px(130), px(32)));
        move_to(self.top_buttons[1].hwnd, rect(w - px(16 + 130 + 8 + 110), px(16), px(110), px(32)));
        move_to(self.top_buttons[2].hwnd, rect(w - px(16 + 130 + 8 + 110 + 8 + 110), px(16), px(110), px(32)));
        move_to(self.top_buttons[3].hwnd, rect(w - px(16 + 130 + 8 + 110 + 8 + 110 + 8 + 130), px(16), px(130), px(32)));
        move_to(self.left, rect(px(17), px(61), px(LEFT_WIDTH - 2), h - px(78)));
        self.update_scroll();

        let x = px(16 + LEFT_WIDTH + 20 + 16);
        let width = (w - x - px(32)).max(px(200));
        let (top, bottom) = (px(76), h - px(32));
        let half = (bottom - top - px(16)) / 2;
        for (i, panel) in self.panels.iter().enumerate() {
            let y = top + i as i32 * (half + px(16));
            let header = rect(x, y, width, px(20));
            let stats = rect(x, y + half - px(88), width, px(88));
            let log = rect(x, y + px(28), width, (stats.top - px(8)) - (y + px(28)));
            panel.area.set([header, log, stats]);
            move_to(panel.log, rect(log.left + px(8), log.top + px(8), width - px(10), log.bottom - log.top - px(12)));
        }
        self.redraw(self.main);
    }

    fn update_scroll(&self) {
        let mut client = rect(0, 0, 0, 0);
        unsafe {
            GetClientRect(self.left, &mut client);
        }
        let max = (self.left_form.height - client.bottom).max(0);
        self.scroll.set(self.scroll.get().clamp(0, max));
        let info = SCROLLINFO {
            cbSize: std::mem::size_of::<SCROLLINFO>() as u32,
            fMask: SIF_RANGE | SIF_PAGE | SIF_POS,
            nMin: 0,
            nMax: self.left_form.height,
            nPage: client.bottom.max(0) as u32 + 1,
            nPos: self.scroll.get(),
            nTrackPos: 0,
        };
        unsafe {
            SetScrollInfo(self.left, SB_VERT, &info, 1);
        }
        place(&self.left_form, self.dpi, self.scroll.get());
    }

    fn scroll_to(&self, position: i32) {
        self.scroll.set(position);
        self.update_scroll();
        self.redraw(self.left);
    }

    // ---- behaviour

    fn load(&self) {
        match Settings::load() {
            Ok(s) => *self.settings.borrow_mut() = s,
            Err(e) => message_box(self.main, "settings.xml", &format!("Could not read the settings: {e}"), MB_ICONERROR),
        }
        let s = self.settings.borrow().clone();
        for (field, value) in self.credentials.iter().zip([&s.client_id, &s.client_secret, &s.posserial, &s.pososversion, &s.qr_url, &s.limit]) {
            set_text(*field, value);
        }
        set_text(self.connection, &s.connection);
        self.hold_accepted.set(s.hold_accepted);
        self.redraw(self.left);
        set_text(self.panels[0].batch, &s.billing_batch.to_string());
        set_text(self.panels[1].batch, &s.wincash_batch.to_string());
        set_text(self.panels[0].log, "Service ready. Configure settings and click 'Start Billing'");
        set_text(self.panels[1].log, "WinCash worker is stopped. Click 'Start WinCash' to start it (and arm its daily schedule).");
        for panel in &self.panels {
            panel.worker.refresh_counts(&s);
        }
        self.tick();
    }

    /// Copies the fields of the window into the settings.
    fn read(&self) -> Settings {
        let mut s = self.settings.borrow().clone();
        let c: Vec<String> = self.credentials.iter().map(|f| get_text(*f).trim().to_string()).collect();
        s.client_id = c[0].clone();
        s.client_secret = c[1].clone();
        s.posserial = c[2].clone();
        s.pososversion = c[3].clone();
        s.qr_url = c[4].clone();
        s.limit = c[5].clone();
        s.hold_accepted = self.hold_accepted.get();
        s.connection = get_text(self.connection).replace(['\r', '\n'], "").trim().to_string();
        s.billing_batch = clamped(&get_text(self.panels[0].batch), s.billing_batch, 1, 500);
        s.wincash_batch = clamped(&get_text(self.panels[1].batch), s.wincash_batch, 1, 500);
        set_text(self.panels[0].batch, &s.billing_batch.to_string());
        set_text(self.panels[1].batch, &s.wincash_batch.to_string());
        *self.settings.borrow_mut() = s.clone();
        s
    }

    /// A wrong Job ID blocks the start: it must never mean "all jobs".
    fn apply_job(&self, index: usize) -> bool {
        let panel = &self.panels[index];
        if panel.worker.busy.load(Ordering::SeqCst) {
            return true;
        }
        let job = match get_text(panel.job).trim() {
            "" => None,
            t => match t.parse::<i64>().ok().filter(|v| *v > 0) {
                Some(v) => Some(v),
                None => {
                    let message = format!("{} Job ID must be a whole number, or empty for all jobs.", panel.worker.source.name());
                    message_box(self.main, "Invalid Job ID", &message, MB_ICONINFORMATION);
                    return false;
                }
            },
        };
        *panel.worker.job.lock().unwrap_or_else(|e| e.into_inner()) = job;
        true
    }

    fn start(&self, index: usize, one_shot: bool) {
        let settings = self.read();
        if !self.apply_job(index) {
            return;
        }
        let panel = &self.panels[index];
        if one_shot {
            panel.worker.start(settings, true);
            return;
        }
        panel.running.set(true);
        if index == 1 {
            self.armed.set(true);
            let (start, stop) = self.window_times(&settings);
            if !in_window(now_minutes(), start, stop) {
                panel.worker.log.event(&format!("Armed - waiting for {}; will start automatically.", settings.schedule_start));
                return;
            }
        }
        panel.worker.start(settings, false);
    }

    fn stop(&self, index: usize) {
        let panel = &self.panels[index];
        panel.running.set(false);
        if index == 1 {
            self.armed.set(false);
        }
        if panel.worker.busy.load(Ordering::SeqCst) {
            panel.worker.request_stop();
            panel.worker.log.event("STOPPED by user - draining in-flight requests, releasing unsent rows...");
        }
    }

    fn window_times(&self, s: &Settings) -> (u32, u32) {
        (time_of_day(&s.schedule_start).unwrap_or(240), time_of_day(&s.schedule_stop).unwrap_or(120))
    }

    /// WinCash: stop at the stop time, resume at the start time (checked every 15 s).
    fn follow_schedule(&self) {
        let s = self.settings.borrow().clone();
        let (start, stop) = self.window_times(&s);
        let panel = &self.panels[1];
        let busy = panel.worker.busy.load(Ordering::SeqCst);
        if self.armed.get() {
            let inside = in_window(now_minutes(), start, stop);
            if inside && !busy {
                panel.worker.log.event(&format!("Scheduled start {}", s.schedule_start));
                panel.worker.start(s.clone(), false);
            } else if !inside && busy && !panel.worker.stop.load(Ordering::SeqCst) {
                panel.worker.log.event(&format!("Scheduled stop {} - waiting for {}", s.schedule_stop, s.schedule_start));
                panel.worker.request_stop();
            }
        }
        let text = if !self.armed.get() {
            format!("Schedule: not armed - WinCash is stopped. Click 'Start WinCash' to arm it (daily run window {} -> {} (local time)).", s.schedule_start, s.schedule_stop)
        } else if busy {
            format!("Schedule: armed, running. Auto-stop at {}, auto-resume at {}.", s.schedule_stop, s.schedule_start)
        } else {
            format!("Schedule: armed - waiting for {}.", s.schedule_start)
        };
        if *self.schedule.borrow() != text {
            *self.schedule.borrow_mut() = text;
            self.redraw(self.left);
        }
    }

    fn tick(&self) {
        if let Some(since) = self.closing.get() {
            let busy = self.panels.iter().any(|p| p.worker.busy.load(Ordering::SeqCst));
            if !busy || since.elapsed() > Duration::from_secs(15) {
                unsafe {
                    DestroyWindow(self.main);
                }
            }
            return;
        }
        if self.checked.get().elapsed() >= Duration::from_secs(15) || self.schedule.borrow().is_empty() {
            self.checked.set(Instant::now());
            self.follow_schedule();
        }
        // one-batch runs and idle workers: refresh the totals now and then
        if self.counted.get().elapsed() >= crate::pipeline::RECOUNT {
            self.counted.set(Instant::now());
            let s = self.settings.borrow().clone();
            for panel in self.panels.iter().filter(|p| !p.worker.busy.load(Ordering::SeqCst)) {
                panel.worker.refresh_counts(&s);
            }
        }
        for (index, panel) in self.panels.iter().enumerate() {
            let worker = &panel.worker;
            let busy = worker.busy.load(Ordering::SeqCst);
            if busy {
                worker.log.status(&worker.progress());
            }
            // a continuous run that ended by itself must not be shown as running
            if !busy && panel.running.get() && !(index == 1 && self.armed.get()) {
                panel.running.set(false);
            }
            if panel.clear_events.get() != worker.log.version() {
                panel.clear_events.set(worker.log.version());
                set_text(panel.log, &worker.log.render());
                unsafe {
                    SendMessageW(panel.log, EM_SETSEL, i32::MAX as usize, i32::MAX as isize);
                    SendMessageW(panel.log, EM_SCROLLCARET, 0, 0);
                }
            }
            let s = worker.stats();
            let now = (busy, [s.total.to_string(), s.accepted.to_string(), s.rejected.to_string(), s.failed.to_string(), format!("{:.2}", s.rate)]);
            if *panel.painted.borrow() != now {
                *panel.painted.borrow_mut() = now;
                let [header, _, stats] = panel.area.get();
                unsafe {
                    InvalidateRect(self.main, &header, 0);
                    InvalidateRect(self.main, &stats, 0);
                }
            }
            // a message box runs its own message loop: show one at a time
            if !self.alerting.get() {
                let alert = worker.alert.lock().unwrap_or_else(|e| e.into_inner()).take();
                if let Some((body, full)) = alert {
                    if full {
                        self.stop(index); // results that cannot be saved must not keep going to ETA
                    }
                    self.alerting.set(true);
                    message_box(self.main, if full { "Database is FULL" } else { "Cannot write to the database" }, &body, MB_ICONERROR);
                    self.alerting.set(false);
                }
            }
        }
        let report = self.report_result.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(text) = report {
            set_text(self.report_text, &text.replace('\n', "\r\n"));
        }
        let tested = self.bench_result.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(test) = tested {
            *self.bench_test.borrow_mut() = Some(test);
            self.testing.set(false);
            self.redraw(self.bench);
        }
        // live: the run table follows every batch
        if unsafe { IsWindowVisible(self.bench) } != 0 {
            unsafe {
                InvalidateRect(self.bench, null(), 0);
            }
        }
        let result = self.test_result.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(result) = result {
            match result {
                Ok(()) => self.say("Test email sent.", false),
                Err(e) => self.say(&format!("Not sent: {e}"), true),
            }
            self.enable_test(true);
        }
    }

    fn say(&self, text: &str, error: bool) {
        *self.message.borrow_mut() = (text.to_string(), error);
        unsafe {
            InvalidateRect(self.dialog, &self.message_area, 0);
        }
    }

    fn enable_test(&self, on: bool) {
        if let Some(b) = self.dialog_form.buttons.iter().find(|b| b.action == Action::Test) {
            unsafe {
                EnableWindow(b.hwnd, i32::from(on));
            }
        }
    }

    fn open_config(&self) {
        let s = self.settings.borrow().clone();
        self.enabled.set(s.email_alerts);
        let values = [s.smtp_server, s.smtp_port.to_string(), s.sender, s.recipients, s.schedule_start, s.schedule_stop, s.billing_concurrency.to_string(), s.wincash_concurrency.to_string()];
        for (field, value) in self.config_fields.iter().zip(values) {
            set_text(*field, &value);
        }
        self.say("", false);
        unsafe {
            // centered on the main window
            let (mut main, mut dialog) = (rect(0, 0, 0, 0), rect(0, 0, 0, 0));
            GetWindowRect(self.main, &mut main);
            GetWindowRect(self.dialog, &mut dialog);
            let x = main.left + (main.right - main.left - (dialog.right - dialog.left)) / 2;
            let y = (main.top + (main.bottom - main.top - (dialog.bottom - dialog.top)) / 2).max(0);
            SetWindowPos(self.dialog, null_mut(), x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER);
            EnableWindow(self.main, 0);
            ShowWindow(self.dialog, SW_SHOW);
            SetFocus(self.config_fields[0]);
        }
    }

    fn close_config(&self) {
        unsafe {
            EnableWindow(self.main, 1);
            ShowWindow(self.dialog, SW_HIDE);
            SetForegroundWindow(self.main);
        }
    }

    /// The settings with the dialog's values, or why they are invalid.
    fn read_config(&self) -> Result<Settings, String> {
        let v: Vec<String> = self.config_fields.iter().map(|f| get_text(*f).trim().to_string()).collect();
        let mut s = self.read();
        s.email_alerts = self.enabled.get();
        s.smtp_port = v[1].parse().ok().filter(|p| *p > 0).ok_or("SMTP port must be a number between 1 and 65535.")?;
        s.smtp_server = v[0].clone();
        s.sender = v[2].clone();
        s.recipients = v[3].replace("\r\n", " ").trim().to_string();
        if s.email_alerts {
            let to = mail::recipients(&s.recipients);
            if s.smtp_server.is_empty() || !mail::valid_address(&s.sender) || to.is_empty() || !to.iter().all(|a| mail::valid_address(a)) {
                return Err("Check the SMTP server, sender and recipient addresses.".into());
            }
        }
        for (text, target) in [(&v[4], &mut s.schedule_start), (&v[5], &mut s.schedule_stop)] {
            let minutes = time_of_day(text).ok_or("Times must be HH:mm (e.g. 04:00).")?;
            *target = format!("{:02}:{:02}", minutes / 60, minutes % 60);
        }
        let number = |t: &str| t.parse::<usize>().ok().filter(|n| (1..=64).contains(n)).ok_or("Concurrent requests must be 1 to 64.");
        s.billing_concurrency = number(&v[6])?;
        s.wincash_concurrency = number(&v[7])?;
        Ok(s)
    }

    fn save(&self, settings: Settings) -> Result<(), String> {
        settings.save().map_err(|e| e.to_string())?;
        *self.settings.borrow_mut() = settings;
        for panel in &self.panels {
            panel.worker.log.event(&format!("Settings saved successfully at {}", chrono::Local::now().format("%H:%M:%S")));
        }
        Ok(())
    }

    /// The report window: text with Copy and Close.
    fn show_report(&self, title: &str, text: &str) {
        set_text(self.report, title);
        set_text(self.report_text, &text.replace("\r\n", "\n").replace('\n', "\r\n"));
        unsafe {
            ShowWindow(self.report, SW_SHOW);
            SetForegroundWindow(self.report);
        }
    }

    fn layout_report(&self) {
        let mut client = rect(0, 0, 0, 0);
        unsafe {
            GetClientRect(self.report, &mut client);
        }
        let px = |v| self.px(v);
        let (w, h) = (client.right, client.bottom);
        move_to(self.report_text, rect(px(12), px(12), w - px(24), h - px(68)));
        move_to(self.report_buttons[0].hwnd, rect(w - px(12 + 100 + 8 + 100), h - px(44), px(100), px(32)));
        move_to(self.report_buttons[1].hwnd, rect(w - px(12 + 100), h - px(44), px(100), px(32)));
        self.redraw(self.report);
    }

    fn run_test(&self) {
        let (settings, client) = (self.read(), self.client.clone());
        if self.testing.get() || !self.apply_job(0) || !self.apply_job(1) {
            return;
        }
        self.testing.set(true);
        let workers = [self.panels[0].worker.clone(), self.panels[1].worker.clone()];
        let result = self.bench_result.clone();
        std::thread::spawn(move || {
            let test = crate::bench::test(&settings, &client, &workers);
            *result.lock().unwrap_or_else(|e| e.into_inner()) = Some(test);
        });
        self.redraw(self.bench);
    }

    fn layout_bench(&self) {
        let mut client = rect(0, 0, 0, 0);
        unsafe {
            GetClientRect(self.bench, &mut client);
        }
        let px = |v| self.px(v);
        let (w, h) = (client.right, client.bottom);
        move_to(self.bench_buttons[0].hwnd, rect(w - px(16 + 100 + 8 + 100 + 8 + 140), h - px(48), px(140), px(32)));
        move_to(self.bench_buttons[1].hwnd, rect(w - px(16 + 100 + 8 + 100), h - px(48), px(100), px(32)));
        move_to(self.bench_buttons[2].hwnd, rect(w - px(16 + 100), h - px(48), px(100), px(32)));
        self.redraw(self.bench);
    }

    /// One card per service: the run step by step (live), then the database test.
    fn paint_bench(&self, dc: HDC, client: RECT) {
        let p = self.palette();
        unsafe {
            FillRect(dc, &client, p.window_brush);
        }
        let px = |v| self.px(v);
        let f = &self.fonts;
        let one = DT_SINGLELINE | DT_VCENTER;
        let test = self.bench_test.borrow();
        text(dc, "⚡ Benchmark", rect(px(16), px(10), px(300), px(28)), f.title, ACCENT, one);
        let head = match (&*test, self.testing.get()) {
            (_, true) => "Testing the database and ETA sign-in...".to_string(),
            (Some(t), _) => match &t.sign_in {
                Ok(ms) => format!("Database {}   ·   ETA sign-in {ms:.0} ms   ·   tested {}", t.database, t.at),
                Err(e) => format!("Database {}   ·   ETA sign-in failed: {e}", t.database),
            },
            _ => String::new(),
        };
        text(dc, &head, rect(px(16), px(40), client.right - px(32), px(18)), f.small, p.label, one | DT_END_ELLIPSIS);

        let width = (client.right - px(44)) / 2;
        for (i, panel) in self.panels.iter().enumerate() {
            let worker = &panel.worker;
            let x = px(16) + i as i32 * (width + px(12));
            let card = rect(x, px(66), width, client.bottom - px(66 + 62));
            round_box(dc, card, px(8), p.panel, p.border);
            let (x, w) = (x + px(14), width - px(28));
            let mut y = card.top + px(10);
            let run = worker.timings.snapshot();
            let stats = worker.stats();
            text(dc, worker.source.name(), rect(x, y, w, px(20)), f.heading, ACCENT, one);
            let (state, color) = match &run {
                Some(r) if r.running => (format!("● Running  {:.1} s", r.seconds), RUNNING),
                Some(r) => (format!("Finished in {:.1} s", r.seconds), p.label),
                None => ("No run yet".to_string(), p.label),
            };
            text(dc, &state, rect(x, y, w, px(20)), f.label, color, one | DT_RIGHT);
            y += px(26);

            // three big numbers
            let busiest = run.as_ref().and_then(|r| r.busiest());
            let tiles = [
                ("Receipts / s", format!("{:.0}", stats.rate), STAT_COLORS[4]),
                ("Done this run", (worker.claimed.load(Ordering::Relaxed)).to_string(), STAT_COLORS[0]),
                ("Bottleneck", busiest.map_or("-".to_string(), |l| l.name.replace(" (DB)", "")), STAT_COLORS[3]),
            ];
            let tile = (w - px(16)) / 3;
            for (n, (title, value, color)) in tiles.iter().enumerate() {
                let at = rect(x + n as i32 * (tile + px(8)), y, tile, px(52));
                round_box(dc, at, px(6), p.input, p.border);
                let title = if n == 1 { "Claimed" } else { title };
                text(dc, title, rect(at.left, at.top + px(5), tile, px(14)), f.stat_label, p.label, one | DT_CENTER);
                let font = if n == 2 { f.label } else { f.stat };
                text(dc, value, rect(at.left, at.top + px(20), tile, px(28)), font, *color, one | DT_CENTER | DT_END_ELLIPSIS);
            }
            y += px(62);

            // columns: step | last | average | bar | percent
            let columns = [x, x + w - px(234), x + w - px(176), x + w - px(110), x + w - px(36)];
            let row = |y: i32, cells: [&str; 3], font: HFONT, color: COLORREF| {
                text(dc, cells[0], rect(columns[0], y, columns[1] - columns[0], px(18)), font, color, one | DT_END_ELLIPSIS);
                text(dc, cells[1], rect(columns[1], y, px(54), px(18)), font, color, one | DT_RIGHT);
                text(dc, cells[2], rect(columns[2], y, px(58), px(18)), font, color, one | DT_RIGHT);
            };
            let bar = |y: i32, share: f64, color: COLORREF| {
                let length = columns[4] - columns[3] - px(8);
                round_box(dc, rect(columns[3], y + px(5), length, px(8)), px(3), p.input, p.input);
                let filled = (f64::from(length) * share.clamp(0.0, 1.0)) as i32;
                if filled > 0 {
                    round_box(dc, rect(columns[3], y + px(5), filled.max(px(4)), px(8)), px(3), color, color);
                }
            };
            text(dc, "Run, step by step", rect(x, y, w, px(18)), f.section, p.text, one);
            y += px(22);
            row(y, ["Step", "Last ms", "Avg ms"], f.stat_label, p.label);
            text(dc, "Busy", rect(columns[3], y, columns[4] - columns[3], px(18)), f.stat_label, p.label, one);
            y += px(20);
            match &run {
                Some(run) if !run.lines.is_empty() => {
                    let top = run.busiest().map_or("", |l| l.name);
                    for l in &run.lines {
                        let color = if l.name == top { STAT_COLORS[3] } else { p.text };
                        row(y, [&l.name.replace(" (DB)", ""), &format!("{:.0}", l.last), &format!("{:.0}", l.avg)], f.small, color);
                        bar(y, l.busy / 100.0, if l.name == top { STAT_COLORS[3] } else { ACCENT });
                        text(dc, &format!("{:.0}%", l.busy), rect(columns[4], y, px(36), px(18)), f.small, color, one | DT_RIGHT);
                        y += px(20);
                    }
                }
                _ => {
                    text(dc, "Press Start or One Batch: the steps appear here and update with every batch.", rect(x, y, w, px(36)), f.small, p.label, DT_LEFT | DT_WORDBREAK);
                    y += px(40);
                }
            }

            y = y.max(card.top + px(10 + 26 + 62 + 42 + 7 * 20)) + px(14);
            text(dc, "Database test (100 rows, rolled back)", rect(x, y, w, px(18)), f.section, p.text, one);
            y += px(24);
            let Some(d) = test.as_ref().map(|t| &t.services[i]) else { continue };
            let slowest = d.steps.iter().skip(2).map(|s| s.1).fold(0.0, f64::max);
            for (name, ms, note) in &d.steps {
                let color = if slowest > 0.0 && *ms >= slowest { STAT_COLORS[3] } else { p.text };
                row(y, [name, &format!("{ms:.1}"), ""], f.small, color);
                text(dc, note, rect(columns[3], y, x + w - columns[3], px(18)), f.small, p.label, one | DT_END_ELLIPSIS);
                y += px(20);
            }
            if let Some(e) = &d.error {
                text(dc, e, rect(x, y, w, px(50)), f.small, STOPPED, DT_LEFT | DT_WORDBREAK);
            }
        }
    }

    /// Runs a report on its own thread, so the window stays responsive.
    fn run_report(&self, title: &'static str, work: impl FnOnce() -> String + Send + 'static) {
        self.show_report(title, "Working...");
        let result = self.report_result.clone();
        std::thread::spawn(move || {
            let text = work();
            *result.lock().unwrap_or_else(|e| e.into_inner()) = Some(text);
        });
    }

    fn clicked(&self, action: Action) {
        match action {
            Action::Bench => {
                unsafe {
                    ShowWindow(self.bench, SW_SHOW);
                    SetForegroundWindow(self.bench);
                }
                self.run_test();
            }
            Action::Retest => self.run_test(),
            Action::CopyBench => {
                let workers = [self.panels[0].worker.clone(), self.panels[1].worker.clone()];
                let text = crate::bench::text(self.bench_test.borrow().as_ref(), &workers);
                // through the report window's edit box, which knows how to copy
                set_text(self.report_text, &text.replace('\n', "\r\n"));
                unsafe {
                    SendMessageW(self.report_text, EM_SETSEL, 0, -1);
                    SendMessageW(self.report_text, WM_COPY, 0, 0);
                }
            }
            Action::CloseBench => unsafe {
                ShowWindow(self.bench, SW_HIDE);
            },
            Action::Indexes => {
                let settings = self.read();
                self.run_report("Recommended indexes", move || crate::bench::indexes(&settings));
            }
            Action::Copy => unsafe {
                SendMessageW(self.report_text, EM_SETSEL, 0, -1);
                SendMessageW(self.report_text, WM_COPY, 0, 0);
            },
            Action::CloseReport => unsafe {
                ShowWindow(self.report, SW_HIDE);
            },
            Action::Theme => {
                self.dark.set(!self.dark.get());
                self.apply_theme();
            }
            Action::Config => self.open_config(),
            Action::Start(i) => self.start(i, false),
            Action::Stop(i) => self.stop(i),
            Action::One(i) => self.start(i, true),
            Action::Clear(i) => self.panels[i].worker.log.clear(),
            Action::Save => {
                if let Err(e) = self.save(self.read()) {
                    message_box(self.main, "Save Settings", &e, MB_ICONERROR);
                }
            }
            Action::Enable => {
                self.enabled.set(!self.enabled.get());
                self.redraw(self.dialog);
            }
            Action::Hold => {
                self.hold_accepted.set(!self.hold_accepted.get());
                self.redraw(self.left);
            }
            Action::Cancel => self.close_config(),
            Action::DialogSave => match self.read_config().and_then(|s| self.save(s)) {
                Ok(()) => {
                    self.close_config();
                    self.follow_schedule();
                }
                Err(e) => self.say(&e, true),
            },
            Action::Test => match self.read_config() {
                Ok(s) => {
                    self.say("Sending...", false);
                    self.enable_test(false);
                    let result = self.test_result.clone();
                    std::thread::spawn(move || {
                        let body = format!("This is a test message from SubmitServ sent at {}.", chrono::Local::now().format("%Y-%m-%d %H:%M:%S"));
                        let sent = mail::send(&s.smtp_server, s.smtp_port, &s.sender, &s.recipients, "[SubmitServ] Test email", &body);
                        *result.lock().unwrap_or_else(|e| e.into_inner()) = Some(sent);
                    });
                }
                Err(e) => self.say(&e, true),
            },
        }
    }

    fn close(&self) {
        // requests already sent finish and are written; unsent rows are released
        self.armed.set(false);
        for panel in &self.panels {
            panel.worker.request_stop();
        }
        self.closing.set(Some(Instant::now()));
        unsafe {
            ShowWindow(self.main, SW_HIDE);
        }
    }

    /// Colors of the edit controls.
    fn color_edit(&self, dc: HDC, edit: HWND) -> LRESULT {
        let p = self.palette();
        let log = self.panels.iter().any(|x| x.log == edit);
        let (text, back, brush) = if log { (p.log_text, p.log, p.log_brush) } else { (p.input_text, p.input, p.input_brush) };
        unsafe {
            SetTextColor(dc, text);
            SetBkColor(dc, back);
        }
        brush as LRESULT
    }
}

/// One procedure for the main window, the left panel and the dialog.
unsafe extern "system" fn procedure(hwnd: HWND, message: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let Some(app) = app() else { return DefWindowProcW(hwnd, message, w, l) };
    match message {
        WM_PAINT => {
            paint(hwnd, |dc, client| {
                if hwnd == app.main {
                    app.paint_main(dc, client);
                } else if hwnd == app.left {
                    app.paint_left(dc, client);
                } else if hwnd == app.dialog {
                    app.paint_dialog(dc, client);
                } else if hwnd == app.bench {
                    app.paint_bench(dc, client);
                } else {
                    FillRect(dc, &client, app.palette().window_brush);
                }
            });
            0
        }
        WM_ERASEBKGND => 1,
        WM_DRAWITEM => {
            app.draw_button(&*(l as *const DRAWITEMSTRUCT));
            1
        }
        WM_CTLCOLOREDIT | WM_CTLCOLORSTATIC => app.color_edit(w as HDC, l as HWND),
        WM_COMMAND if l != 0 && (w >> 16) as u32 == BN_CLICKED => {
            if let Some(action) = app.button_at(l as HWND).map(|b| b.action) {
                app.clicked(action);
            }
            0
        }
        WM_TIMER => {
            app.tick();
            0
        }
        WM_SIZE if hwnd == app.main => {
            app.layout();
            0
        }
        WM_SIZE if hwnd == app.bench => {
            app.layout_bench();
            0
        }
        WM_CLOSE if hwnd == app.bench => {
            ShowWindow(hwnd, SW_HIDE);
            0
        }
        WM_GETMINMAXINFO if hwnd == app.bench => {
            let info = &mut *(l as *mut MINMAXINFO);
            info.ptMinTrackSize = POINT { x: app.px(860), y: app.px(640) };
            0
        }
        WM_SIZE if hwnd == app.report => {
            app.layout_report();
            0
        }
        WM_CLOSE if hwnd == app.report => {
            ShowWindow(hwnd, SW_HIDE);
            0
        }
        WM_GETMINMAXINFO if hwnd == app.main => {
            let info = &mut *(l as *mut MINMAXINFO);
            info.ptMinTrackSize = POINT { x: app.px(960), y: app.px(640) };
            0
        }
        WM_VSCROLL if hwnd == app.left => {
            let mut info: SCROLLINFO = std::mem::zeroed();
            info.cbSize = std::mem::size_of::<SCROLLINFO>() as u32;
            info.fMask = SIF_ALL;
            GetScrollInfo(hwnd, SB_VERT, &mut info);
            let page = info.nPage as i32;
            app.scroll_to(match (w & 0xFFFF) as i32 {
                SB_TOP => 0,
                SB_BOTTOM => i32::MAX,
                SB_LINEUP => info.nPos - app.px(40),
                SB_LINEDOWN => info.nPos + app.px(40),
                SB_PAGEUP => info.nPos - page,
                SB_PAGEDOWN => info.nPos + page,
                SB_THUMBTRACK | SB_THUMBPOSITION => info.nTrackPos,
                _ => info.nPos,
            });
            0
        }
        WM_MOUSEWHEEL if hwnd == app.left => {
            let delta = i32::from((w >> 16) as u16 as i16);
            app.scroll_to(app.scroll.get() - delta * app.px(60) / 120);
            0
        }
        WM_CLOSE if hwnd == app.main => {
            app.close();
            0
        }
        WM_CLOSE if hwnd == app.dialog => {
            app.close_config();
            0
        }
        WM_DESTROY if hwnd == app.main => {
            PostQuitMessage(0);
            0
        }
        _ => DefWindowProcW(hwnd, message, w, l),
    }
}

fn build() -> App {
    let dpi = screen_dpi();
    let px = |v: i32| v * dpi / 96;
    let fonts = Fonts {
        title: font(px(18), FW_BOLD, "Segoe UI"),
        heading: font(px(16), FW_BOLD, "Segoe UI"),
        section: font(px(14), FW_BOLD, "Segoe UI"),
        label: font(px(12), FW_SEMIBOLD, "Segoe UI"),
        small: font(px(11), FW_NORMAL, "Segoe UI"),
        small_bold: font(px(11), FW_SEMIBOLD, "Segoe UI"),
        stat_label: font(px(10), FW_SEMIBOLD, "Segoe UI Symbol"),
        stat: font(px(20), FW_BOLD, "Segoe UI"),
        input: font(px(12), FW_NORMAL, "Consolas"),
        log: font(px(11), FW_NORMAL, "Consolas"),
        button: font(px(12), FW_SEMIBOLD, "Segoe UI Symbol"),
        check: font(px(12), FW_NORMAL, "Segoe UI"),
    };
    register("SubmitServWindow", Some(procedure));

    // size of the .NET window, kept inside the screen
    let mut work = rect(0, 0, 1280, 800);
    unsafe {
        SystemParametersInfoW(SPI_GETWORKAREA, 0, std::ptr::addr_of_mut!(work).cast(), 0);
    }
    let centered = |width: i32, height: i32, style: u32| {
        let mut r = rect(0, 0, px(width), px(height));
        unsafe {
            AdjustWindowRectEx(&mut r, style, 0, 0);
        }
        let (w, h) = ((r.right - r.left).min(work.right - work.left), (r.bottom - r.top).min(work.bottom - work.top));
        rect(work.left + (work.right - work.left - w) / 2, work.top + (work.bottom - work.top - h) / 2, w, h)
    };
    let style = WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN;
    let main = create("SubmitServWindow", "Submit Service", style, 0, centered(1100, 820, style), null_mut(), null_mut());
    let dialog_style = WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_CLIPCHILDREN;
    let dialog = create("SubmitServWindow", "Submit Service - Config", dialog_style, 0, centered(520, 720, dialog_style), main, null_mut());
    let left = create("SubmitServWindow", "", WS_CHILD | WS_VISIBLE | WS_VSCROLL | WS_CLIPCHILDREN, WS_EX_CONTROLPARENT, rect(0, 0, 10, 10), main, null_mut());

    let top = |value: &str, action| make_button(main, value, action, rect(0, 0, 10, 10), GRAY, fonts.button);
    let top_buttons = [top("☀  Light Mode", Action::Theme), top("⚙  Config", Action::Config), top("Indexes", Action::Indexes), top("⚡ Benchmark", Action::Bench)];
    let report_style = WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN;
    let report = create("SubmitServWindow", "Report", report_style, 0, centered(860, 640, report_style), main, null_mut());
    let text_style = WS_CHILD | WS_VISIBLE | WS_VSCROLL | WS_HSCROLL | ES_MULTILINE as u32 | ES_READONLY as u32 | ES_AUTOVSCROLL as u32 | ES_AUTOHSCROLL as u32;
    let report_text = create("EDIT", "", text_style, 0, rect(0, 0, 10, 10), report, fonts.input);
    let bottom = |value: &str, action, color| make_button(report, value, action, rect(0, 0, 10, 10), color, fonts.button);
    let report_buttons = [bottom("Copy", Action::Copy, ACCENT), bottom("Close", Action::CloseReport, GRAY)];
    let bench = create("SubmitServWindow", "Benchmark", report_style, 0, centered(980, 720, report_style), main, null_mut());
    let bottom = |value: &str, action, color| make_button(bench, value, action, rect(0, 0, 10, 10), color, fonts.button);
    let bench_buttons = [bottom("Test again", Action::Retest, GREEN_BUTTON), bottom("Copy", Action::CopyBench, ACCENT), bottom("Close", Action::CloseBench, GRAY)];

    // ---- left panel, 448 wide inside (leaving room for the scroll bar)
    let mut b = Builder { parent: left, dpi, fonts: &fonts, form: Form::default() };
    let (x, full, half) = (15, 432, 212);
    let mut y = 16;
    b.text("Configuration Settings", x, y, full, 22, fonts.heading, Role::Accent);
    y += 38;
    let mut credentials = [null_mut(); 6];
    for (i, name) in ["client_id", "client_secret", "posserial", "pososversion", "qrURL", "limit"].into_iter().enumerate() {
        b.label(name, x, y, full);
        credentials[i] = b.input(x, y + 20, full);
        y += 64;
    }
    b.label("Server Connection String", x, y, full);
    let connection = b.field(x, y + 20, full, 90, ES_MULTILINE as u32 | ES_AUTOVSCROLL as u32);
    y += 126;
    b.text("Controls", x, y, full, 20, fonts.section, Role::Accent);
    y += 32;
    let mut jobs = [null_mut(); 2];
    let mut batches = [null_mut(); 2];
    let schedule_area;
    for (i, (worker, start, stop)) in [("Billing worker", "Start Billing", "Stop Billing"), ("WinCash worker", "Start WinCash", "Stop WinCash")].into_iter().enumerate() {
        b.label(worker, x, y, full);
        jobs[i] = b.input(x, y + 20, full);
        y += 60;
        b.text("Batch size (receipts / request)", x, y, full, 16, fonts.small_bold, Role::Label);
        batches[i] = b.input(x, y + 19, full);
        y += 59;
        b.button(start, Action::Start(i), x, y, half, 32, ACCENT);
        b.button(stop, Action::Stop(i), x + half + 8, y, half, 32, ACCENT);
        y += if i == 0 { 44 } else { 36 };
    }
    schedule_area = b.area(x, y, full, 32);
    y += 40;
    b.button("", Action::Hold, x, y, full, 22, ACCENT);
    y += 34;
    b.button("Clear Billing Log", Action::Clear(0), x, y, half, 32, ACCENT);
    b.button("Clear WinCash Log", Action::Clear(1), x + half + 8, y, half, 32, ACCENT);
    y += 44;
    b.button("💾 Save Settings", Action::Save, x, y, 220, 32, GREEN_BUTTON);
    y += 54;
    b.button("One Batch (Billing)", Action::One(0), x, y, half, 40, RED_BUTTON);
    b.button("One Batch (WinCash)", Action::One(1), x + half + 8, y, half, 40, RED_BUTTON);
    y += 56;
    b.form.height = px(y);
    let left_form = b.form;
    let watermark = wide("Job ID (empty = all jobs)");
    for job in jobs {
        unsafe {
            SendMessageW(job, EM_SETCUEBANNER, 1, watermark.as_ptr() as LPARAM);
        }
    }

    // ---- Config dialog
    let mut b = Builder { parent: dialog, dpi, fonts: &fonts, form: Form::default() };
    let (x, full, half) = (29, 462, 225);
    let mut fields = [null_mut(); 8];
    b.text("Email Alerts (WinCash worker start / stop)", x, 28, full, 20, fonts.section, Role::Accent);
    b.button("", Action::Enable, x, 58, 200, 22, ACCENT);
    let mut y = 90;
    for (i, name) in ["SMTP server", "SMTP port", "Sender email"].into_iter().enumerate() {
        b.label(name, x, y, full);
        fields[i] = b.input(x, y + 19, full);
        y += 59;
    }
    b.label("Recipient emails (comma or semicolon separated)", x, y, full);
    fields[3] = b.field(x, y + 19, full, 56, ES_MULTILINE as u32 | ES_AUTOVSCROLL as u32);
    y += 87;
    b.text("WinCash Worker Schedule (local time)", x, y, full, 20, fonts.section, Role::Accent);
    b.text("Once you click Start WinCash, the worker runs from the start time until the stop time (next day if the stop time is earlier). Stop WinCash disarms the schedule.",
        x, y + 26, full, 32, fonts.small, Role::Label);
    y += 66;
    b.label("Auto-start time (HH:mm)", x, y, half);
    b.label("Auto-stop time (HH:mm)", x + half + 12, y, half);
    fields[4] = b.input(x, y + 19, half);
    fields[5] = b.input(x + half + 12, y + 19, half);
    y += 66;
    b.text("Concurrent ETA requests (1-64, next Start)", x, y, full, 20, fonts.section, Role::Accent);
    y += 28;
    b.label("Billing", x, y, half);
    b.label("WinCash", x + half + 12, y, half);
    fields[6] = b.input(x, y + 19, half);
    fields[7] = b.input(x + half + 12, y + 19, half);
    y += 57;
    let message_area = b.area(x, y, full, 30);
    y += 34;
    b.button("Send Test Email", Action::Test, x + full - 356, y, 140, 32, GRAY);
    b.button("Save", Action::DialogSave, x + full - 208, y, 100, 32, GREEN_BUTTON);
    b.button("Cancel", Action::Cancel, x + full - 100, y, 100, 32, GRAY);
    let dialog_form = b.form;
    place(&dialog_form, dpi, 0);

    let client = Arc::new(Client::new());
    let panel = |index: usize, source| {
        let style = WS_CHILD | WS_VISIBLE | WS_VSCROLL | ES_MULTILINE as u32 | ES_READONLY as u32 | ES_AUTOVSCROLL as u32;
        let log = create("EDIT", "", style, 0, rect(0, 0, 10, 10), main, fonts.log);
        Panel {
            worker: Worker::new(source, client.clone()),
            log,
            job: jobs[index],
            batch: batches[index],
            clear_events: Cell::new(0),
            running: Cell::new(false),
            painted: RefCell::default(),
            area: Cell::new([rect(0, 0, 0, 0); 3]),
        }
    };
    let panels = [panel(0, Source::Billing), panel(1, Source::WinCash)];
    unsafe {
        SendMessageW(credentials[1], windows_sys::Win32::UI::Controls::EM_SETPASSWORDCHAR, '●' as usize, 0);
    }

    App {
        main,
        left,
        dialog,
        dpi,
        palettes: [Palette::new(true), Palette::new(false)],
        dark: Cell::new(true),
        left_form,
        dialog_form,
        scroll: Cell::new(0),
        top_buttons,
        report,
        report_text,
        report_buttons,
        client: client.clone(),
        report_result: Arc::default(),
        bench,
        bench_buttons,
        bench_result: Arc::default(),
        bench_test: RefCell::default(),
        testing: Cell::new(false),
        credentials,
        connection,
        schedule_area,
        schedule: RefCell::default(),
        config_fields: fields,
        enabled: Cell::new(true),
        hold_accepted: Cell::new(true),
        message: RefCell::default(),
        message_area,
        panels,
        settings: RefCell::new(Settings::default()),
        armed: Cell::new(false),
        checked: Cell::new(Instant::now()),
        counted: Cell::new(Instant::now()),
        closing: Cell::new(None),
        test_result: Arc::default(),
        alerting: Cell::new(false),
        fonts,
    }
}

pub fn run() {
    unsafe {
        SetProcessDPIAware();
    }
    let app = Rc::new(build());
    APP.with(|a| *a.borrow_mut() = Some(app.clone()));
    app.layout();
    app.apply_theme();
    app.load();
    unsafe {
        ShowWindow(app.main, SW_SHOW);
        SetTimer(app.main, TIMER, 500, None);
        let mut message: MSG = std::mem::zeroed();
        while GetMessageW(&mut message, null_mut(), 0, 0) > 0 {
            // Tab moves between the controls
            let owner = if IsWindowVisible(app.dialog) != 0 { app.dialog } else { app.main };
            if IsDialogMessageW(owner, &message) == 0 {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }
    APP.with(|a| a.borrow_mut().take());
}
