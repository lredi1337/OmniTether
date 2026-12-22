import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "com.omnitether.app"
    compileSdk { version = release(37) { minorApiLevel = 2 } }

    defaultConfig {
        applicationId = "com.omnitether.app"
        minSdk = 26
        targetSdk = 36
        versionCode = 6
        versionName = "0.5.0"
    }

    // Ключ релиза хранится вне репозитория: файл из OMNITETHER_SIGNING или ~/.omnitether-signing/keystore.properties
    // (storeFile, storePassword, keyAlias, keyPassword). Без него apk остаётся неподписанным:
    // отладочная подпись незаметна, а обновление с ней не встанет поверх выпущенной версии.
    val signingFile = (System.getenv("OMNITETHER_SIGNING")?.let { file(it) }
        ?: File(System.getProperty("user.home"), ".omnitether-signing/keystore.properties"))
    val releaseSigning = if (signingFile.isFile) {
        val p = Properties().apply { signingFile.inputStream().use { load(it) } }
        p.getProperty("storeFile")?.let { store ->
            signingConfigs.create("release") {
                storeFile = file(store)
                storePassword = p.getProperty("storePassword")
                keyAlias = p.getProperty("keyAlias")
                keyPassword = p.getProperty("keyPassword")
            }
        }
    } else null

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = releaseSigning
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true // версия приложения в hello (BuildConfig.VERSION_NAME)
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

dependencies {
    val composeBom = platform("androidx.compose:compose-bom:2026.12.00")
    implementation(composeBom)
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core")
    implementation("androidx.compose.ui:ui-tooling-preview")
    debugImplementation("androidx.compose.ui:ui-tooling")

    implementation("androidx.core:core-ktx:1.20.0")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.1")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.11.0")

    // звук: Java-порт libopus (Concentus), без NDK
    implementation("io.github.jaredmdobson:concentus:1.0.2")

    // шифрование совместимо с ПК (тестовые векторы), адреса локальной сети
    testImplementation("junit:junit:4.13.2")
}
