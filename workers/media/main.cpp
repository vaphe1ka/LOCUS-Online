// Linux-only isolated media worker. No gameplay, database or network APIs.
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/error.h>
#include <libavutil/log.h>
#include <libavutil/base64.h>
#include <libswscale/swscale.h>
}
#include <algorithm>
#include <array>
#include <cstring>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <string_view>

namespace {
constexpr std::int64_t MaxPixels = 33554432;
constexpr std::int64_t MaxSeconds = 86400;
constexpr int Strict = AV_EF_CRCCHECK | AV_EF_BITSTREAM | AV_EF_BUFFER | AV_EF_EXPLODE;
constexpr int ThumbWidth=192, ThumbHeight=108;
constexpr int ThumbBytes=ThumbWidth*ThumbHeight*3;
constexpr const char* Input = "/input";

struct Format {
    AVFormatContext* value = nullptr;
    ~Format() { if (value) avformat_close_input(&value); }
};
struct Codec {
    AVCodecContext* value = nullptr;
    ~Codec() { avcodec_free_context(&value); }
};
struct Packet {
    AVPacket* value = av_packet_alloc();
    ~Packet() { av_packet_free(&value); }
};
struct Frame {
    AVFrame* value = av_frame_alloc();
    ~Frame() { av_frame_free(&value); }
};

bool Header(std::string_view format) {
    std::ifstream file(Input, std::ios::binary | std::ios::ate);
    const auto size = file.tellg();
    const bool audio = format == "wav" || format == "mp3" || format == "ogg";
    if (size < 12 || size > (audio ? 256LL : 24LL) * 1024 * 1024) return false;
    file.seekg(0);
    std::array<unsigned char, 12> head{}, tail{};
    if (!file.read(reinterpret_cast<char*>(head.data()), head.size())) return false;
    if (format == "wav") {
        // Only ordinary RIFF/WAVE, not RF64 or streaming placeholder sizes.
        const auto bytes = static_cast<std::uint32_t>(head[4]) |
            (static_cast<std::uint32_t>(head[5]) << 8) |
            (static_cast<std::uint32_t>(head[6]) << 16) |
            (static_cast<std::uint32_t>(head[7]) << 24);
        return std::string_view(reinterpret_cast<const char*>(head.data()), 4) == "RIFF" &&
            std::string_view(reinterpret_cast<const char*>(head.data()+8), 4) == "WAVE" &&
            static_cast<std::int64_t>(bytes) + 8 == static_cast<std::int64_t>(size);
    }
    if (format == "ogg") {
        // Require one complete logical stream, no chained or multiplexed Ogg.
        // FFmpeg can otherwise treat a truncated final page as normal EOF.
        file.seekg(0);
        std::array<unsigned char,27> page{};
        std::array<unsigned char,255> lacing{};
        std::array<unsigned char,65025> payload{};
        std::array<std::uint32_t,256> crcTable{};
        for (unsigned i=0;i<256;++i) {
            std::uint32_t crc=i<<24;
            for (int b=0;b<8;++b)
                crc=(crc<<1)^((crc&0x80000000u)?0x04c11db7u:0u);
            crcTable[i]=crc;
        }
        const auto read32=[](const unsigned char* p) {
            return std::uint32_t(p[0])|(std::uint32_t(p[1])<<8)|
                (std::uint32_t(p[2])<<16)|(std::uint32_t(p[3])<<24);
        };
        std::uint32_t serial=0,sequence=0;
        bool first=true,continued=false;
        while (file.read(reinterpret_cast<char*>(page.data()),page.size())) {
            if (std::string_view(reinterpret_cast<const char*>(page.data()),4)!="OggS" ||
                page[4]!=0 || (page[5]&~7u) || bool(page[5]&1)!=continued ||
                bool(page[5]&2)!=first) return false;
            if (first) serial=read32(page.data()+14);
            if (read32(page.data()+14)!=serial || read32(page.data()+18)!=sequence++) return false;
            first=false;
            const unsigned count=page[26];
            if (!file.read(reinterpret_cast<char*>(lacing.data()),count)) return false;
            unsigned length=0;
            for (unsigned j=0;j<count;++j) length+=lacing[j];
            if (!file.read(reinterpret_cast<char*>(payload.data()),length)) return false;
            const auto expected=read32(page.data()+22);
            for (unsigned j=22;j<26;++j) page[j]=0;
            std::uint32_t crc=0;
            const auto add=[&](const unsigned char* bytes,unsigned n) {
                for (unsigned j=0;j<n;++j)
                    crc=(crc<<8)^crcTable[((crc>>24)^bytes[j])&255u];
            };
            add(page.data(),static_cast<unsigned>(page.size()));
            add(lacing.data(),count);
            add(payload.data(),length);
            if (crc!=expected) return false;
            continued=count ? lacing[count-1]==255 : continued;
            if (page[5]&4) return !continued && file.peek()==std::char_traits<char>::eof();
        }
        return false;
    }
    if (format == "mp3") return true; // forced demuxer and codec, no extension probing
    if (format == "png") {
        const std::array<unsigned char,8> signature{137,80,78,71,13,10,26,10};
        for (std::size_t i=0; i<signature.size(); ++i) if (head[i]!=signature[i]) return false;
        file.seekg(-12, std::ios::end);
        return bool(file.read(reinterpret_cast<char*>(tail.data()),tail.size())) &&
            tail == std::array<unsigned char,12>{0,0,0,0,'I','E','N','D',0xae,0x42,0x60,0x82};
    }
    file.seekg(-2, std::ios::end);
    return head[0]==0xff && head[1]==0xd8 && head[2]==0xff &&
        bool(file.read(reinterpret_cast<char*>(tail.data()),2)) && tail[0]==0xff && tail[1]==0xd9;
}

bool AllowedCodec(std::string_view format, AVCodecID id) {
    if (format=="mp3") return id==AV_CODEC_ID_MP3;
    if (format=="ogg") return id==AV_CODEC_ID_VORBIS;
    if (format=="png") return id==AV_CODEC_ID_PNG;
    if (format=="jpeg") return id==AV_CODEC_ID_MJPEG;
    return id==AV_CODEC_ID_PCM_U8 || id==AV_CODEC_ID_PCM_S16LE ||
        id==AV_CODEC_ID_PCM_S24LE || id==AV_CODEC_ID_PCM_S32LE || id==AV_CODEC_ID_PCM_F32LE;
}

struct Decoded {
    bool audio = false;
    std::int64_t samples = 0;
    int rate = 0, channels = 0, width = 0, height = 0, images = 0;
    std::array<unsigned char,ThumbBytes> thumbnail{};
    bool MakeThumbnail(const AVFrame& f) {
        // Preserve aspect ratio, fit inside a fixed opaque RGB canvas.
        const int w=std::max(1,std::min(ThumbWidth, f.width*ThumbHeight/f.height));
        const int h=std::max(1,std::min(ThumbHeight, f.height*ThumbWidth/f.width));
        Frame scaled;
        if(!scaled.value)return false;
        scaled.value->format=AV_PIX_FMT_RGB24;
        scaled.value->width=w;scaled.value->height=h;
        if(av_frame_get_buffer(scaled.value,32)<0)return false;
        auto* sws=sws_getContext(f.width,f.height,static_cast<AVPixelFormat>(f.format),
            w,h,AV_PIX_FMT_RGB24,SWS_BILINEAR,nullptr,nullptr,nullptr);
        if(!sws)return false;
        const int rows=sws_scale(sws,f.data,f.linesize,0,f.height,scaled.value->data,scaled.value->linesize);
        sws_freeContext(sws);
        if(rows!=h)return false;
        for(int y=0;y<h;++y)
            std::memcpy(thumbnail.data()+((y+(ThumbHeight-h)/2)*ThumbWidth+(ThumbWidth-w)/2)*3,
                scaled.value->data[0]+y*scaled.value->linesize[0],w*3);
        return true;
    }
    bool Add(const AVFrame& f) {
        if ((f.flags & AV_FRAME_FLAG_CORRUPT) || f.decode_error_flags) return false;
        if (audio) {
            const auto n = f.ch_layout.nb_channels;
            if (f.nb_samples <= 0 || f.sample_rate < 8000 || f.sample_rate > 192000 ||
                n < 1 || n > 2) return false;
            if (!rate) { rate = f.sample_rate; channels = n; }
            if (rate != f.sample_rate || channels != n ||
                f.nb_samples > MaxSeconds * rate - samples) return false;
            samples += f.nb_samples;
            return true;
        }
        if (++images != 1 || f.width < 1 || f.width > 8192 || f.height < 1 ||
            f.height > 8192 || static_cast<std::int64_t>(f.width)*f.height > MaxPixels) return false;
        width = f.width; height = f.height;
        return MakeThumbnail(f);
    }
};

bool Decode(std::string_view kind, Decoded& result) {
    if (!Header(kind)) return false;
    result.audio = kind=="wav" || kind=="mp3" || kind=="ogg";
    const auto* demux = av_find_input_format(kind=="png" ? "png_pipe" :
        kind=="jpeg" ? "jpeg_pipe" : kind=="wav" ? "wav" : kind=="ogg" ? "ogg" : "mp3");
    if (!demux) return false;
    Format input;
    input.value = avformat_alloc_context();
    if (!input.value) return false;
    input.value->max_streams = 1;
    input.value->error_recognition = Strict;
    AVDictionary* options = nullptr;
    if (av_dict_set(&options, "protocol_whitelist", "file", 0)<0) {
        av_dict_free(&options); return false;
    }
    const int opened = avformat_open_input(&input.value, Input, demux, &options);
    const bool unused = av_dict_count(options)!=0;
    av_dict_free(&options);
    if (opened<0 || unused || input.value->nb_streams!=1) return false;
    const auto* params = input.value->streams[0]->codecpar;
    if (params->codec_type != (result.audio ? AVMEDIA_TYPE_AUDIO : AVMEDIA_TYPE_VIDEO) ||
        !AllowedCodec(kind,params->codec_id)) return false;
    const auto* decoder = avcodec_find_decoder(params->codec_id);
    if (!decoder) return false;
    Codec codec;
    codec.value = avcodec_alloc_context3(decoder);
    if (!codec.value || avcodec_parameters_to_context(codec.value,params)<0) return false;
    codec.value->thread_count = 1;
    codec.value->err_recognition = Strict;
    codec.value->max_pixels = MaxPixels;
    if (avcodec_open2(codec.value,decoder,nullptr)<0) return false;
    Packet packet;
    Frame frame;
    if (!packet.value || !frame.value) return false;
    const auto drain = [&](bool flushing) {
        while (true) {
            const int ret = avcodec_receive_frame(codec.value,frame.value);
            if (ret==AVERROR(EAGAIN)) return !flushing;
            if (ret==AVERROR_EOF) return flushing;
            if (ret<0 || !result.Add(*frame.value)) return false;
            av_frame_unref(frame.value);
        }
    };
    int ret = 0;
    while ((ret=av_read_frame(input.value,packet.value))>=0) {
        if (packet.value->stream_index!=0 || (packet.value->flags & AV_PKT_FLAG_CORRUPT) ||
            avcodec_send_packet(codec.value,packet.value)<0 || !drain(false)) return false;
        av_packet_unref(packet.value);
    }
    if (ret!=AVERROR_EOF || (input.value->pb && input.value->pb->error<0) ||
        avcodec_send_packet(codec.value,nullptr)<0 || !drain(true)) return false;
    return result.audio ? result.samples>0 : result.images==1;
}
}

int main(int argc,char** argv) {
    if (argc!=2) return 64;
    const std::string_view kind=argv[1];
    if (kind!="wav" && kind!="mp3" && kind!="ogg" && kind!="png" && kind!="jpeg") return 64;
    av_log_set_level(AV_LOG_ERROR);
    Decoded result;
    if (!Decode(kind,result)) {
        std::cout<<"{\"protocolVersion\":2,\"ok\":false}\n";
        return 2;
    }
    std::cout<<"{\"protocolVersion\":2,\"ok\":true,\"format\":\""<<kind<<"\"";
    if (result.audio)
        std::cout<<",\"sampleFrames\":"<<result.samples<<",\"sampleRate\":"<<result.rate
                 <<",\"channels\":"<<result.channels;
    else {
        std::array<char,AV_BASE64_SIZE(ThumbBytes)> encoded{};
        if(!av_base64_encode(encoded.data(),encoded.size(),result.thumbnail.data(),ThumbBytes))return 1;
        std::cout<<",\"width\":"<<result.width<<",\"height\":"<<result.height
                 <<",\"thumbnailRgb\":\""<<encoded.data()<<"\"";
    }
    std::cout<<"}\n";
}
