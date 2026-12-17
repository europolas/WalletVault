# UniFFI/JNA resolves native symbols and callbacks by their generated names.
# App UI classes may be optimized and obfuscated; native boundary names may not.
-keep class uniffi.** { *; }
-keep class com.sun.jna.** { *; }
# These USB entry points are also asserted in the packaged APK linkage check.
-keep class lt.walletvault.phone.UsbMailbox { *; }
-keep class lt.walletvault.phone.SafExchangeFolder { *; }
-keepnames class lt.walletvault.phone.MainActivity
-keepclassmembers class * implements com.sun.jna.Callback { *; }
-keepclasseswithmembernames,includedescriptorclasses class * {
    native <methods>;
}
# JNA also contains desktop AWT convenience methods. Android never calls them;
# the AWT runtime is absent by design, not a missing phone dependency.
-dontwarn java.awt.Component
-dontwarn java.awt.GraphicsEnvironment
-dontwarn java.awt.HeadlessException
-dontwarn java.awt.Window
