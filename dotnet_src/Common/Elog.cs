using System;
using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;

namespace PlDotNET.Common
{
    /// <summary>
    /// A simple class used to report messages in PostgreSQL.
    /// </summary>
    public class Elog
    {
        /// <summary>
        /// Reports a log message in PostgreSQL.
        /// </summary>
        public static void Debug(string message)
        {
            pldotnet_Elog(14, message);
        }

        /// <summary>
        /// Reports a log message in PostgreSQL.
        /// </summary>
        public static void Log(string message)
        {
            pldotnet_Elog(15, message);
        }

        /// <summary>
        /// Reports an information message in PostgreSQL.
        /// </summary>
        public static void Info(string message)
        {
            pldotnet_Elog(17, message);
        }

        /// <summary>
        /// Reports a notice message in PostgreSQL.
        /// </summary>
        public static void Notice(string message)
        {
            pldotnet_Elog(18, message);
        }

        /// <summary>
        /// Reports a warning message in PostgreSQL.
        /// </summary>
        public static void Warning(string message)
        {
            pldotnet_Elog(19, message);
        }

        /// <summary>
        /// Reports an error message in PostgreSQL.
        /// </summary>
        [DoesNotReturn]
        public static void Error(string message)
        {
            throw new Exception(message);
        }

        /// <summary>
        /// C function declared in pldotnet_main.h.
        /// See ::pldotnet_Elog().
        /// </summary>
        [DllImport("pldotnet")]
        private static extern void pldotnet_Elog(int level, [MarshalAs(UnmanagedType.LPUTF8Str)] string message);
    }
}