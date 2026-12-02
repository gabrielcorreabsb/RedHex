fn main() {
    println!("cargo:rustc-link-arg-cdylib=/DELAYLOAD:redhex-probe-delayed.dll");
    println!("cargo:rustc-link-lib=delayimp");
}
