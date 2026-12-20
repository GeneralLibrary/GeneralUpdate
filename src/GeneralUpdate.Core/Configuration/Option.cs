using System;
using System.Collections.Concurrent;
using System.Text;

namespace GeneralUpdate.Core.Configuration
{
    /// <summary>
    ///     Base class for strongly-typed update option keys.
    ///     Uses a simple registry pattern backed by <see cref="ConcurrentDictionary{TKey, TValue}" />,
    ///     replacing the Netty ConstantPool pattern used in earlier versions.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>Option</c> implements a global registry for option names, ensuring each name maps to a
    ///         unique option instance. Instances are obtained or created via the
    ///         <see cref="ValueOf{T}(string, T)" /> static method.
    ///     </para>
    ///     <para>
    ///         This class uses double-checked locking (via the <c>_lock</c> object) to ensure thread-safe creation
    ///         and registration of option instances. The underlying <c>_registry</c> dictionary uses
    ///         <see cref="ConcurrentDictionary{TKey, TValue}" /> to support high-concurrency reads.
    ///     </para>
    ///     <para>
    ///         Usage example:
    ///         <code>
    ///             var option = Option.ValueOf&lt;int&gt;("MAXCONCURRENCY", 3);
    ///             int defaultValue = option.DefaultValue; // 3
    ///         </code>
    ///     </para>
    /// </remarks>
    /// <seealso cref="Option{T}" />
    public class Option
    {
        /// <summary>
        ///     The global option registry storing all created option instances.
        ///     Keys are option names (strings), values are <see cref="Option" /> instances.
        /// </summary>
        private static readonly ConcurrentDictionary<string, Option> _registry = new();

        /// <summary>
        ///     The unique name identifier for this option.
        ///     Remains unique throughout the application lifetime.
        /// </summary>
        public string Name { get; }

        /// <summary>
        ///     Protected constructor to prevent direct instantiation.
        ///     Instances should be created via the <see cref="ValueOf{T}(string, T)" /> static method.
        /// </summary>
        /// <param name="name">The unique name identifier for the option.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="name" /> is <c>null</c>.</exception>
        protected Option(string name)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
        }

        /// <summary>
        ///     Gets or creates an <see cref="Option{T}" /> instance for the specified name.
        ///     If an option with the specified name already exists, the existing instance is returned;
        ///     otherwise, a new instance is created with the provided default value.
        ///     Subsequent calls with the same name will always return the same instance (singleton pattern).
        /// </summary>
        /// <typeparam name="T">The type of the option value.</typeparam>
        /// <param name="name">The unique name identifier for the option.</param>
        /// <param name="defaultValue">The default value used when the option is not explicitly set.</param>
        /// <returns>
        ///     The <see cref="Option{T}" /> instance corresponding to <paramref name="name" />.
        /// </returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="name" /> is <c>null</c>.</exception>
        public static Option<T> ValueOf<T>(string name, T defaultValue = default!)
        {
            // GetOrAdd is lock-free on ConcurrentDictionary. Under contention the
            // factory may run multiple times, but only one instance is stored and
            // returned by all racing callers. The factory must be side-effect-free.
            var raw = _registry.GetOrAdd(name, _ => new Option<T>(name, defaultValue));

            // If the existing entry was registered with a different type T, create a new one.
            // This is the same "last writer wins" behavior as the original lock-based implementation.
            if (raw is Option<T> typed)
                return typed;

            var replacement = new Option<T>(name, defaultValue);
            _registry[name] = replacement;
            return replacement;
        }

        /// <summary>
        ///     Returns the string representation of the option name.
        /// </summary>
        /// <returns>The unique name identifier of the option.</returns>
        public override string ToString() => Name;

        /// <summary>
        ///     Returns the hash code based on the option name.
        /// </summary>
        /// <returns>The hash code of the option name.</returns>
        public override int GetHashCode() => Name.GetHashCode();

        /// <summary>
        ///     Determines whether two options are equal based on their names.
        /// </summary>
        /// <param name="obj">The object to compare.</param>
        /// <returns>
        ///     <c>true</c> if <paramref name="obj" /> is an <see cref="Option" /> with the same name;
        ///     otherwise <c>false</c>.
        /// </returns>
        public override bool Equals(object? obj)
            => obj is Option other && Name == other.Name;

        // ──────────────────────────────────────
        //  Predefined framework option keys
        // ──────────────────────────────────────

        public static Option<AppType> AppType { get; } = ValueOf<AppType>("APPTYPE", Configuration.AppType.Client);

        public static Option<DiffMode> DiffMode { get; } = ValueOf<DiffMode>("DIFFMODE", Configuration.DiffMode.Serial);

        public static Option<Encoding> Encoding { get; } = ValueOf<Encoding>("COMPRESSENCODING", System.Text.Encoding.UTF8);

        public static Option<Format> Format { get; } = ValueOf<Format>("COMPRESSFORMAT", Configuration.Format.Zip);

        public static Option<int?> DownloadTimeout { get; } = ValueOf<int?>("DOWNLOADTIMEOUT", 30);

        public static Option<bool?> PatchEnabled { get; } = ValueOf<bool?>("PATCH", true);

        /// <remarks>
        ///     Defaults to <c>true</c> since 11.0.0 (previously <c>false</c>): updates stage a
        ///     pre-change snapshot in the journal and can roll back when health verification
        ///     fails. Set to <c>false</c> to restore the legacy immediate-install behaviour
        ///     without a rollback capability.
        /// </remarks>
        public static Option<bool?> BackupEnabled { get; } = ValueOf<bool?>("BACKUP", true);

        public static Option<bool> LaunchClientAfterUpdate { get; } = ValueOf<bool>("LAUNCHCLIENTAFTERUPDATE", true);

        public static Option<TimeSpan?> PollInterval { get; } = ValueOf<TimeSpan?>("POLLINTERVAL", null);

        public static Option<TimeSpan> StartupHealthTimeout { get; } = ValueOf<TimeSpan>("STARTUPHEALTHTIMEOUT", TimeSpan.FromSeconds(120));

        public static Option<bool> StartupVerificationEnabled { get; } = ValueOf<bool>("STARTUPVERIFICATIONENABLED", true);

        public static Option<int> MaxConcurrency { get; } = ValueOf<int>("MAXCONCURRENCY", 3);

        public static Option<bool> EnableResume { get; } = ValueOf<bool>("ENABLERESUME", true);

        public static Option<int> RetryCount { get; } = ValueOf<int>("RETRYCOUNT", 3);

        public static Option<bool> VerifyChecksum { get; } = ValueOf<bool>("VERIFYCHECKSUM", true);

        public static Option<TimeSpan> RetryInterval { get; } = ValueOf<TimeSpan>("RETRYINTERVAL", TimeSpan.FromSeconds(1));
    }

    /// <summary>
    ///     A strongly-typed update option key with a default value.
    ///     Instances are obtained via <see cref="Option.ValueOf{T}(string, T)" />.
    /// </summary>
    /// <typeparam name="T">The type of the option value.</typeparam>
    /// <remarks>
    ///     <para>
    ///         <c>Option{T}</c> is a sealed class that inherits from <see cref="Option" />,
    ///         adding type-safe default value storage on top of the base class.
    ///     </para>
    ///     <para>
    ///         This class works together with <see cref="OptionValue{T}" /> —
    ///         <c>Option{T}</c> defines the option's "key" and default value,
    ///         while <c>OptionValue{T}</c> stores the option's runtime "value".
    ///     </para>
    /// </remarks>
    /// <seealso cref="Option" />
    /// <seealso cref="OptionValue{T}" />
    public sealed class Option<T> : Option
    {
        /// <summary>
        ///     The default value used when the option is not explicitly set.
        /// </summary>
        public T DefaultValue { get; }

        /// <summary>
        ///     Internal constructor called by <see cref="Option.ValueOf{T}(string, T)" />.
        /// </summary>
        /// <param name="name">The unique name identifier for the option.</param>
        /// <param name="defaultValue">The default value for the option.</param>
        internal Option(string name, T defaultValue) : base(name)
        {
            DefaultValue = defaultValue;
        }
    }
}
