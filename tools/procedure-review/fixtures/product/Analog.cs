void LoadedOutput()
{
    Route(J4);
    try
    {
        SetLoad(50);
        WaitMs(250);
        var v = ReadRms();
        Publish("loaded", v, "V");
    }
    finally { OpenLoad(); }
}

void MeasurePair()
{
    var (left, right) = CapturePair();
    Publish("left", left, "V");
    Publish("right", right, "V");
}
