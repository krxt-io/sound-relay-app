%global debug_package %{nil}
%global __os_install_post %{nil}
Name: sound_relay
Version: %{app_version}
Release: 1
Summary: Share and route desktop audio
License: MIT
Source0: Sound-Relay-v%{version}-Linux-x64.tar.gz
Source1: sound-relay.desktop
Source2: sound-relay.png
ExclusiveArch: x86_64
AutoReqProv: no
Requires: glibc, libgcc, libstdc++, libX11, libXext, libXrender, libXi
Requires: libICE, libSM, fontconfig, libicu, openssl-libs, krb5-libs
Requires: ca-certificates, tzdata
Requires: libz.so.1()(64bit)
Recommends: pulseaudio-utils, openssh-clients
Provides: sound-relay = %{version}-%{release}

%description
Share browser-tab or desktop audio online, and mirror playback to multiple
local devices. The package includes the .NET runtime and its license notices.

%prep
%setup -q -n Sound-Relay-v%{version}-Linux-x64

%install
mkdir -p %{buildroot}/opt/sound-relay %{buildroot}%{_bindir} \
    %{buildroot}%{_datadir}/applications %{buildroot}%{_datadir}/pixmaps
cp -a . %{buildroot}/opt/sound-relay/
ln -s /opt/sound-relay/SoundRelay %{buildroot}%{_bindir}/sound-relay
install -m 0644 %{SOURCE1} %{buildroot}%{_datadir}/applications/sound-relay.desktop
install -m 0644 %{SOURCE2} %{buildroot}%{_datadir}/pixmaps/sound-relay.png
install -D -m 0644 LICENSE %{buildroot}%{_licensedir}/%{name}/LICENSE

%files
%license %{_licensedir}/%{name}/LICENSE
/opt/sound-relay
%{_bindir}/sound-relay
%{_datadir}/applications/sound-relay.desktop
%{_datadir}/pixmaps/sound-relay.png
