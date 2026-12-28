# kotlinx.serialization keeps its generated serializers; nothing else needs special rules yet.
-keepattributes *Annotation*, InnerClasses
-keepclassmembers class io.github.moontechnologiesco.mooncam.protocol.** { *** Companion; *** serializer(...); }

# MediaPipe calls Java from native code and reads its protobufs by reflection.
-keep class com.google.mediapipe.** { *; }
-keep class com.google.protobuf.** { *; }
-dontwarn com.google.mediapipe.proto.**
-dontwarn javax.lang.model.**
-dontwarn autovalue.shaded.**
# Optional parts of MediaPipe that MoonCam does not use (image embedding with an on-device language model).
-dontwarn com.google.ai.edge.litertlm.**
-dontwarn com.google.auto.value.**
