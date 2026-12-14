' Station 2
SUB TestAttenuator
  CALL Route("J4")
  CALL SetLoad(50)
  CALL WaitMs(250)
  v = ReadRms()
  CALL SaveResult("loaded", v)
  CALL OpenLoad()
END SUB
