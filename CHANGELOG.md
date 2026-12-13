# Sound Relay changelog

## 1.4.5

- Tab sharing returns focus to the selected browser tab when supported. The host controls explain where to get the listening link.
- Added a laptop Docker launcher that starts a loopback relay and a temporary public tunnel.

## 1.4.4

- Added keyboard-accessible volume and mute controls to the listener page. Each browser keeps its settings when reconnecting.
- Added connection details for the audio format, time to first audio, and most recent recovery time.

The browser checks covered Windows playback-device capture and Chrome tab capture through the hosted relay. They exercised password enforcement, independent listener controls, reconnects, and share termination.

## 1.4.3

- Added session status checks so listeners can recognize a clean stop after missing the final WebSocket message.
- Shortened silent-connection detection and staggered browser reconnect attempts.
- Added configurable hosted relay capacity and support for distributing new rooms across multiple relay addresses.

Local load checks reached 2,400 simulated listeners in one room and across 300 rooms. The hosted and public-tunnel browser checks exercised tab isolation and closing the selected tab.
