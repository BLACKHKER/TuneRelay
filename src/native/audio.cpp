// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <endpointvolume.h>
#include <bcrypt.h>
#include <wrl.h>
#include <memory>
#include <new>

using Microsoft::WRL::ComPtr;
using Microsoft::WRL::FtmBase;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;
using Microsoft::WRL::ClassicCom;
#define API extern "C" __declspec(dllexport)
#define CHECK(expr) do { HRESULT hr_ = (expr); if (FAILED(hr_)) return hr_; } while (0)

// COM objects used for capture are created, consumed and released on one thread.
struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};

struct Handle {
    HANDLE value = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    ~Handle() { if (value) CloseHandle(value); }
};

class Activation final : public RuntimeClass<RuntimeClassFlags<ClassicCom>,
                                             IActivateAudioInterfaceCompletionHandler, FtmBase> {
public:
    Handle done;
    HRESULT result = E_PENDING;
    ComPtr<IAudioClient> client;
    STDMETHODIMP ActivateCompleted(IActivateAudioInterfaceAsyncOperation* operation) override {
        HRESULT activation = E_FAIL;
        ComPtr<IUnknown> object;
        result = operation->GetActivateResult(&activation, &object);
        if (SUCCEEDED(result)) result = activation;
        if (SUCCEEDED(result)) result = object.As(&client);
        SetEvent(done.value);
        return S_OK;
    }
};

struct Capture {
    Apartment apartment;
    Handle samples;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> reader;
    ~Capture() { if (client) client->Stop(); }
};

API HRESULT AudioOpen(Capture** output) {
    if (!output) return E_POINTER;
    *output = nullptr;
    std::unique_ptr<Capture> capture(new (std::nothrow) Capture());
    if (!capture) return E_OUTOFMEMORY;
    CHECK(capture->apartment.result);
    auto callback = Microsoft::WRL::Make<Activation>();
    if (!callback || !callback->done.value || !capture->samples.value) return E_OUTOFMEMORY;
    AUDIOCLIENT_ACTIVATION_PARAMS params{};
    params.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
    params.ProcessLoopbackParams.TargetProcessId = GetCurrentProcessId();
    params.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE;
    PROPVARIANT variant{};
    variant.vt = VT_BLOB;
    variant.blob.cbSize = sizeof(params);
    variant.blob.pBlobData = reinterpret_cast<BYTE*>(&params);
    ComPtr<IActivateAudioInterfaceAsyncOperation> operation;
    CHECK(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient),
                                      &variant, callback.Get(), &operation));
    if (WaitForSingleObject(callback->done.value, 5000) != WAIT_OBJECT_0)
        return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    CHECK(callback->result);
    capture->client = callback->client;
    WAVEFORMATEX format{WAVE_FORMAT_PCM, 2, 44100, 44100 * 4, 4, 16, 0};
    const DWORD flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
    CHECK(capture->client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 0, 0, &format, nullptr));
    CHECK(capture->client->SetEventHandle(capture->samples.value));
    CHECK(capture->client->GetService(IID_PPV_ARGS(&capture->reader)));
    CHECK(capture->client->Start());
    *output = capture.release();
    return S_OK;
}

API HRESULT AudioRead(Capture* capture, BYTE* pcm, unsigned capacityFrames, unsigned* frames) {
    if (!capture || !pcm || !frames) return E_POINTER;
    *frames = 0;
    UINT32 available = 0;
    CHECK(capture->reader->GetNextPacketSize(&available));
    if (!available) return S_OK;
    BYTE* data = nullptr;
    DWORD flags = 0;
    CHECK(capture->reader->GetBuffer(&data, &available, &flags, nullptr, nullptr));
    if (available > capacityFrames) {
        capture->reader->ReleaseBuffer(available);
        return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    }
    const size_t bytes = size_t(available) * 4;
    if (flags & AUDCLNT_BUFFERFLAGS_SILENT) ZeroMemory(pcm, bytes);
    else CopyMemory(pcm, data, bytes);
    CHECK(capture->reader->ReleaseBuffer(available));
    *frames = available;
    return S_OK;
}

API void AudioClose(Capture* capture) { delete capture; }

static HRESULT GetEndpoint(const wchar_t* id, ComPtr<IMMDevice>& device) {
    ComPtr<IMMDeviceEnumerator> devices;
    CHECK(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER,
                           IID_PPV_ARGS(&devices)));
    if (id && *id) return devices->GetDevice(id, &device);
    return devices->GetDefaultAudioEndpoint(eRender, eMultimedia, &device);
}

API HRESULT EndpointDefault(wchar_t* id, unsigned characters) {
    Apartment apartment;
    ComPtr<IMMDevice> device;
    CHECK(GetEndpoint(nullptr, device));
    LPWSTR value = nullptr;
    CHECK(device->GetId(&value));
    auto err = wcscpy_s(id, characters, value);
    CoTaskMemFree(value);
    return err ? HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER) : S_OK;
}

API HRESULT EndpointMute(const wchar_t* id, int requested, int* current) {
    if (!id || !*id || !current) return E_INVALIDARG;
    Apartment apartment;
    ComPtr<IMMDevice> device;
    CHECK(GetEndpoint(id, device));
    ComPtr<IAudioEndpointVolume> endpoint;
    CHECK(device->Activate(__uuidof(IAudioEndpointVolume), CLSCTX_INPROC_SERVER, nullptr, &endpoint));
    if (requested >= 0) CHECK(endpoint->SetMute(requested != 0, nullptr));
    BOOL muted = FALSE;
    CHECK(endpoint->GetMute(&muted));
    *current = muted ? 1 : 0;
    return S_OK;
}

// Windows 11 supplies RFC 8439 through CNG. Key handles are scoped to the channel.
API NTSTATUS AeadKey(const BYTE* key, BCRYPT_KEY_HANDLE* handle) {
    return BCryptGenerateSymmetricKey(BCRYPT_CHACHA20_POLY1305_ALG_HANDLE, handle, nullptr, 0,
                                      const_cast<BYTE*>(key), 32, 0);
}
API void AeadFree(BCRYPT_KEY_HANDLE key) { BCryptDestroyKey(key); }
API NTSTATUS AeadPacket(BCRYPT_KEY_HANDLE key, int encrypt, BYTE* nonce, BYTE* aad,
                        ULONG aadLen, BYTE* input, ULONG length, BYTE* output, BYTE* tag) {
    BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO info;
    BCRYPT_INIT_AUTH_MODE_INFO(info);
    info.pbNonce = nonce;
    info.cbNonce = 12;
    info.pbAuthData = aad;
    info.cbAuthData = aadLen;
    info.pbTag = tag;
    info.cbTag = 16;
    ULONG written = 0;
    if (encrypt)
        return BCryptEncrypt(key, input, length, &info, nullptr, 0, output, length, &written, 0);
    return BCryptDecrypt(key, input, length, &info, nullptr, 0, output, length, &written, 0);
}
