using Xunit;

namespace SatsaviDB.Tests;

public sealed class ErrorHandlingContractTests
{
    [Fact]
    public void Exception_PreservesInnerExceptionAndStronglyTypedCode()
    {
        var cause = new IOException("storage failed");

        var exception = new SatsaviException("write failed",
            (int)ResultCode.IoErr, ExtendedResultCode.IoErrWrite, cause);

        Assert.Same(cause, exception.InnerException);
        Assert.Equal(ResultCode.IoErr, exception.ResultCode);
        Assert.Equal((int)ResultCode.IoErr, exception.SatsaviErrorCode);
        Assert.Equal(ExtendedResultCode.IoErrWrite,
            exception.SatsaviExtendedErrorCode);
        Assert.False(exception.IsTransient);
    }

    [Theory]
    [InlineData(ResultCode.Busy, true)]
    [InlineData(ResultCode.Locked, true)]
    [InlineData(ResultCode.Constraint, false)]
    [InlineData(ResultCode.Corrupt, false)]
    public void IsTransient_ClassifiesOnlyRetryableCoordinationFailures(
        ResultCode code, bool expected)
    {
        var exception = new SatsaviException("failure", code);

        Assert.Equal(expected, exception.IsTransient);
    }
}
