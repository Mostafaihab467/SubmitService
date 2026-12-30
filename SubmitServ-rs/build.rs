fn main() {
    // the logo as the icon of the exe and its windows
    embed_resource::compile("app.rc", embed_resource::NONE).manifest_optional().expect("cannot compile app.rc");
    println!("cargo:rerun-if-changed=assets/app_logo.ico");
    // Modern-looking standard controls (Common Controls 6).
    println!("cargo:rustc-link-arg-bins=/MANIFEST:EMBED");
    println!("cargo:rustc-link-arg-bins=/MANIFESTDEPENDENCY:type='win32' name='Microsoft.Windows.Common-Controls' version='6.0.0.0' processorArchitecture='*' publicKeyToken='6595b64144ccf1df' language='*'");
    println!("cargo:rerun-if-changed=build.rs");
}
