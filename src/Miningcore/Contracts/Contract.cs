using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Miningcore.Contracts;

public static class Contract
{
    public static void Requires<TException>(
        [DoesNotReturnIf(false)] bool predicate,
        [CallerArgumentExpression(nameof(predicate))] string message = "")
        where TException : Exception, new()
    {
        if(!predicate)
        {
            if(typeof(TException) == typeof(ArgumentException))
                throw new ArgumentException(message);

            throw new TException();
        }
    }

    public static void RequiresNonNull(
        [NotNull] object? parameter,
        [CallerArgumentExpression(nameof(parameter))] string message = "")
    {
        if(parameter == null)
            throw new ArgumentNullException(message, $"{message} must not be null");
    }
}
