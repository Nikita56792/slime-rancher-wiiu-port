#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <sstream>
#include <string>
#include <vector>

#include "hlslcc.h"

class SilentReflection : public HLSLccReflection {
public:
    std::vector<std::string> errors;
    void OnDiagnostics(const std::string &error, int line, bool isError) override {
        if (isError) {
            std::ostringstream oss;
            oss << "line " << line << ": " << error;
            errors.push_back(oss.str());
        }
    }
};

static std::vector<char> readFile(const std::string &path) {
    std::ifstream f(path, std::ios::binary | std::ios::ate);
    if (!f) return {};
    std::streamsize sz = f.tellg();
    if (sz <= 0) return {};
    f.seekg(0, std::ios::beg);
    std::vector<char> buf((size_t)sz);
    if (!f.read(buf.data(), sz)) return {};
    return buf;
}

static bool writeFile(const std::string &path, const std::string &data) {
    std::ofstream f(path, std::ios::binary);
    if (!f) return false;
    f.write(data.data(), (std::streamsize)data.size());
    return (bool)f;
}

static int translateOne(const std::string &inPath, const std::string &outPath, unsigned int flags, GLLang lang) {
    auto buf = readFile(inPath);
    if (buf.empty()) {
        std::cerr << "ERR read: " << inPath << "\n";
        return 1;
    }
    GlExtensions ext;
    memset(&ext, 0, sizeof(ext));
    ext.ARB_explicit_attrib_location = 1;
    ext.ARB_explicit_uniform_location = 0;
    ext.ARB_shading_language_420pack = 1;

    GLSLCrossDependencyData deps;
    HLSLccSamplerPrecisionInfo sp;
    SilentReflection refl;
    GLSLShader result;

    int ok = TranslateHLSLFromMem(buf.data(), flags, lang, &ext, &deps, sp, refl, &result);
    if (!ok || result.sourceCode.empty()) {
        std::cerr << "ERR translate: " << inPath;
        for (const auto &e : refl.errors) std::cerr << " | " << e;
        std::cerr << "\n";
        return 2;
    }
    if (!writeFile(outPath, result.sourceCode)) {
        std::cerr << "ERR write: " << outPath << "\n";
        return 3;
    }
    return 0;
}

int main(int argc, char **argv) {
    // Unity OpenGL Core flags (matches Unity 5.6/2017.1 platform-15 GLCore output):
    // - HLSLCC_FLAG_TRANSLATE_MATRICES: emits hlslcc_mtx4x4<Name>[4]
    // - HLSLCC_FLAG_DISABLE_GLOBALS_STRUCT: emits standalone uniforms (no $Globals struct)
    // - HLSLCC_FLAG_REMOVE_UNUSED_GLOBALS: prunes dead uniforms
    // - HLSLCC_FLAG_COMBINE_TEXTURE_SAMPLERS: combines HLSL tex+sampler into GLSL sampler2D
    // - HLSLCC_FLAG_INOUT_SEMANTIC_NAMES: emits in_POSITION0, vs_TEXCOORD0, SV_Target0
    // - HLSLCC_FLAG_GLOBAL_CONSTS_NEVER_IN_UBO: standalone uniforms (not UBO)
    // - HLSLCC_FLAG_DISABLE_EXPLICIT_LOCATIONS: let our preprocessor assign canonical layout(location)
    unsigned int flags =
        HLSLCC_FLAG_TRANSLATE_MATRICES |
        HLSLCC_FLAG_DISABLE_GLOBALS_STRUCT |
        HLSLCC_FLAG_REMOVE_UNUSED_GLOBALS |
        HLSLCC_FLAG_INOUT_SEMANTIC_NAMES |
        HLSLCC_FLAG_GLOBAL_CONSTS_NEVER_IN_UBO |
        HLSLCC_FLAG_DISABLE_EXPLICIT_LOCATIONS;

    GLLang lang = LANG_420;

    if (argc >= 3 && std::string(argv[1]) == "--batch") {
        // Batch mode: TSV file with `in_dxbc_path\tout_glsl_path` per line
        std::ifstream list(argv[2]);
        if (!list) {
            std::cerr << "Cannot open batch file: " << argv[2] << "\n";
            return 1;
        }
        std::string line;
        int okCount = 0, errCount = 0;
        while (std::getline(list, line)) {
            auto tab = line.find('\t');
            if (tab == std::string::npos) continue;
            std::string inP = line.substr(0, tab);
            std::string outP = line.substr(tab + 1);
            if (!outP.empty() && outP.back() == '\r') outP.pop_back();
            if (translateOne(inP, outP, flags, lang) == 0) okCount++;
            else errCount++;
        }
        std::cout << "Batch done: ok=" << okCount << " err=" << errCount << "\n";
        return errCount == 0 ? 0 : 1;
    }

    if (argc < 3) {
        std::cerr << "Usage: dxbc2glsl IN.dxbc OUT.glsl\n"
                  << "       dxbc2glsl --batch LIST.tsv\n";
        return 1;
    }
    return translateOne(argv[1], argv[2], flags, lang);
}
