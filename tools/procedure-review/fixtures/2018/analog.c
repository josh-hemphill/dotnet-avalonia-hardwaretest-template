void measure_loaded(void) {
    route(J4);
    set_load(50);
    wait_ms(200);
    double v = read_rms();
    record("loaded", v);
    open_load();
}
