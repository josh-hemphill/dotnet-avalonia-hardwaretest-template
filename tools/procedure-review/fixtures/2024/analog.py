def loaded_output(station):
    station.route("J4")
    try:
        station.set_load(50)
        station.wait_ms(200)
        v = station.read_rms()
        station.record("loaded", v, "V")
    finally:
        station.open_load()

def measure_pair(station):
    left, right = station.capture_pair()
    station.record("left", left, "V")
    station.record("right", right, "V")
    station.record("delta", left - right, "V")

def run_analog(station):
    station.reset()
    loaded_output(station)
    measure_pair(station)
