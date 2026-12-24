def record(station, name, value, unit):
    station.rows.append((name, round(value, 3), unit))
