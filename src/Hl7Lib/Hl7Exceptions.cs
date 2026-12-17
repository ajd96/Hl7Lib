namespace Hl7Lib;

/// <summary>Base type for errors raised by this library. Messages never contain patient data values.</summary>
public class Hl7Exception : Exception
{
    public Hl7Exception() { }
    public Hl7Exception(string message) : base(message) { }
    public Hl7Exception(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The text is not a well-formed HL7 v2 message.</summary>
public class Hl7ParseException : Hl7Exception
{
    public Hl7ParseException() { }
    public Hl7ParseException(string message) : base(message) { }
    public Hl7ParseException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A path such as <c>PID-5-1</c> is malformed, or names a segment the message does not contain.</summary>
public class Hl7PathException : Hl7Exception
{
    public Hl7PathException() { }
    public Hl7PathException(string message) : base(message) { }
    public Hl7PathException(string message, Exception innerException) : base(message, innerException) { }
}
