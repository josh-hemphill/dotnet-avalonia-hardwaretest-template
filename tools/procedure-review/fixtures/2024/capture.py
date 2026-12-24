def capture_pair(station):
    station.arm("left", "right")
    station.trigger()
    return station.read("left"), station.read("right")
