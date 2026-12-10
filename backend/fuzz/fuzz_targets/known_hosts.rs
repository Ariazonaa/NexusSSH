#![no_main]

libfuzzer_sys::fuzz_target!(|data: &[u8]| nexus_core_fuzz::run("known_hosts", data));
