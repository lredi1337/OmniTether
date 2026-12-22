//! Значки, манифест и версия exe; библиотеки, которые загружаются при первом вызове.

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=res");
    // в Windows N нет Media Foundation: с обычной загрузкой программа там не запустилась бы вовсе, а так не работает только камера
    println!("cargo:rustc-link-arg=/DELAYLOAD:mfplat.dll");
    // без манифеста, то есть в тестах, Windows подставляет старую comctl32, где нет нужных функций
    println!("cargo:rustc-link-arg=/DELAYLOAD:comctl32.dll");
    println!("cargo:rustc-link-arg=delayimp.lib");
    // comctl32 нужна только самой программе, а не тестам
    println!("cargo:rustc-link-arg=/IGNORE:4199");

    let version = env!("CARGO_PKG_VERSION");
    let macros = [format!("VERSION_TEXT=\"{version}\""), format!("VERSION_NUMBERS={},0", version.replace('.', ","))];
    embed_resource::compile("res/resources.rc", &macros).manifest_required().expect("ресурсы exe");
}
