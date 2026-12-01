#include "app/song_set_manifest.h"
#include "app/song_archive.h"
#include "core/chart_json.h"
#include "core/judgement.h"
#include <filesystem>
#include <array>
#include <string_view>
#include <fstream>
#include <iostream>

namespace fs=std::filesystem;
using namespace locus;
namespace {
bool Write(const fs::path& path,const std::string& bytes) {
    std::ofstream stream(path,std::ios::binary|std::ios::trunc);
    stream.write(bytes.data(),static_cast<std::streamsize>(bytes.size()));
    stream.close(); return static_cast<bool>(stream);
}

// Original 16-second PCM click track. Integer synthesis, deterministic
// across hosts; no external music, codec, network or licensing dependency.
std::string TestAudio() {
    constexpr unsigned rate=48000,frames=16*rate,beat=rate/2;
    std::string bytes;
    bytes.reserve(44+2*frames);
    const auto little=[&](unsigned value,unsigned count){
        for(unsigned i=0;i<count;++i)bytes.push_back(static_cast<char>((value>>(8*i))&255));
    };
    bytes+="RIFF";little(36+2*frames,4);bytes+="WAVEfmt ";
    little(16,4);little(1,2);little(1,2);little(rate,4);little(rate*2,4);
    little(2,2);little(16,2);bytes+="data";little(2*frames,4);
    for(unsigned i=0;i<frames;++i){
        const unsigned phase=i%beat;
        int value=0;
        if(phase<2400){
            const int period=(i/beat)%4==0?48:96;
            const int wave=static_cast<int>(phase%period)<period/2?1:-1;
            value=wave*11000*static_cast<int>(2400-phase)/2400;
        }
        little(static_cast<unsigned>(value)&65535u,2);
    }
    return bytes;
}
bool Playable(const fs::path& root) {
    const auto source=root/"source";
    if(!fs::create_directory(source))return false;
    app::SongSetManifest manifest;
    manifest.id="online-test-clicks";manifest.title="LOCUS Test Pulse";
    manifest.artist="LOCUS";manifest.audioFile="music.wav";manifest.bpm=120;
    manifest.offsetMs=0;manifest.tempoMap={{0,120}};
    manifest.mapper="LOCUS";
    core::LoadedChart chart;
    chart.title="First online play";chart.difficultyId="bbaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    chart.audioPath=manifest.audioFile;chart.route.tempoMap=manifest.tempoMap;
    constexpr std::array<core::Heading,12> pattern={
        core::Heading::Down,core::Heading::Right,core::Heading::Up,core::Heading::Right,
        core::Heading::Down,core::Heading::Left,core::Heading::UpLeft,core::Heading::Up,
        core::Heading::Up,core::Heading::Right,core::Heading::DownRight,core::Heading::Down};
    for(int tick=4;tick<=28;tick+=2)
        chart.route.turns.push_back({tick,pattern[static_cast<std::size_t>((tick-4)/2)%pattern.size()],tick*500});
    std::string m,c,error;
    if(!core::PrepareChartForSong(chart,16,error)||!app::EncodeSongSetManifest(manifest,m,error)||
        !core::SerializeChartJson(chart,c,error)||!Write(source/"set.locus.json",m)||
        !Write(source/"music.wav",TestAudio())||!Write(source/"pulse.json",c)||
        !app::ExportSongSetArchive(source,{source/"pulse.json"},root/"online-test.locuspack",error)){
        std::cerr<<error<<'\n';return false;
    }
    return true;
}
}
int main(int argc,char** argv) {
    if(argc==3&&std::string_view(argv[1])=="--playable")return Playable(fs::u8path(argv[2]))?0:1;
    if (argc!=2) return 1;
    const auto root=fs::u8path(argv[1]), source=root/"source";
    fs::create_directory(source);
    app::SongSetManifest manifest;
    manifest.id="worker-fixture"; manifest.title="Test"; manifest.artist="Fixture";
    manifest.mapper="Mapper"; manifest.tags={"tech","stream"};
    manifest.audioFile="music.wav"; manifest.bpm=120.0; manifest.offsetMs=0;
    manifest.tempoMap={{0,120.0}};
    core::LoadedChart chart;
    chart.title="Hard"; chart.difficultyId="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    chart.audioPath=manifest.audioFile; chart.route.tempoMap=manifest.tempoMap;
    chart.route.turns={{2,core::Heading::UpRight,1000},{4,core::Heading::Left,2000}};
    std::string m,c,error,bytes;
    const auto file=source/"hard.json";
    core::ReplayTrace trace;
    trace.judgementVersion=core::kJudgementRulesVersion;
    trace.events={{core::ReplayAction::Up,1.0},{core::ReplayAction::Right,1.0},
                  {core::ReplayAction::Left,2.0}};
    if (!app::EncodeSongSetManifest(manifest,m,error) ||
        !core::SerializeChartJson(chart,c,error) ||
        !Write(source/"set.locus.json",m) ||
        !Write(file,c) || !Write(source/"music.wav","opaque audio fixture") ||
        !app::ExportSongSetArchive(source,{file},root/"fixture.locuspack",error) ||
        !core::EncodeReplay(trace,bytes) || !Write(root/"valid.replay",bytes)) {
        std::cerr<<error<<'\n'; return 1;
    }
    trace.offsetSeconds=0.125;
    if (!core::EncodeReplay(trace,bytes) || !Write(root/"offset.replay",bytes)) return 1;
    trace.offsetSeconds=0;
    trace.events.back()={core::ReplayAction::Finish,0};
    if (!core::EncodeReplay(trace,bytes) || !Write(root/"finish.replay",bytes)) return 1;
    trace.events.back()={core::ReplayAction::Advance,10000};
    if (!core::EncodeReplay(trace,bytes) || !Write(root/"late.replay",bytes)) return 1;
    trace.events.pop_back();
    if (!core::EncodeReplay(trace,bytes) || !Write(root/"partial.replay",bytes)) return 1;
    return 0;
}
