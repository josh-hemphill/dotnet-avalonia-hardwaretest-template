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
    Arm(Left, Right);
    Trigger();
    double left = Read(Left), right = Read(Right);
    Publish("left", left, "V");
    Publish("right", right, "V");
}
