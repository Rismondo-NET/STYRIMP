using System;

namespace Platform.Core.Services
{
    public class AccessRejectedException : Exception
    {
        public AccessRejectedException(string message) : base(message) { }
    }
}
