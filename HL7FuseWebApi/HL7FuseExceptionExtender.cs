using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HL7FuseWebApi
{
    public static class HL7FuseExceptionExtender
    {
        public static Exception GetHL7FuseInnerMostException(this Exception ex)
        {
            if (ex == null)
                throw new ArgumentNullException("ex");

            Exception current = ex;
            while (current.InnerException != null)
            {
                current = current.InnerException;
            }
            return current;
        }
    }
}
