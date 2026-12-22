//! В Windows N нет Media Foundation: с обычной загрузкой программа там не запустилась бы вовсе, а так не работает только камера.

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rustc-link-arg=/DELAYLOAD:mfplat.dll");
    println!("cargo:rustc-link-arg=delayimp.lib");
}
