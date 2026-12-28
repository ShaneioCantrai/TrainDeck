plugins {
    id("com.android.application")
}

android {
    namespace = "ca.maplevibe.traindeck"
    compileSdk = 36

    defaultConfig {
        applicationId = "ca.maplevibe.traindeck"
        minSdk = 26
        targetSdk = 36
        versionCode = 3
        versionName = "0.3.0"
    }

    buildTypes {
        release {
            isMinifyEnabled = false
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20260814")
}
