# kotlinx.serialization keeps its generated serializers; nothing else needs special rules yet.
-keepattributes *Annotation*, InnerClasses
-keepclassmembers class io.github.moontechnologiesco.mooncam.protocol.** { *** Companion; *** serializer(...); }

# MediaPipe calls Java from native code and reads its protobufs by reflection.
-keep class com.google.mediapipe.** { *; }
-keep class com.google.protobuf.** { *; }
# Its logger finds its caller by class name on the stack. Renamed, MediaPipe's first class fails to load and the
# phone never finds the person ("no caller found on the stack").
-keep class com.google.common.flogger.** { *; }
-dontwarn com.google.mediapipe.proto.**
-dontwarn javax.lang.model.**
-dontwarn autovalue.shaded.**
# Optional parts of MediaPipe that MoonCam does not use (image embedding with an on-device language model).
-dontwarn com.google.ai.edge.litertlm.**
-dontwarn com.google.auto.value.**
