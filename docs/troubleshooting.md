# Troubleshoot Sound Relay

## My headphones are missing from Additional outputs

Play a sound through the device from **Windows Settings → System → Sound**. Then select **Refresh** in Sound Relay. Windows may show a built-in headphone jack under **Speakers**. If two connections appear as one Windows playback device, Sound Relay can only select that entry once. [See the local device picker](sound-relay-local.png)

For an explicitly selected source, route the app playing the audio to that device under **Windows Settings → System → Sound → Volume mixer**.

## My browser tab shares silence

Use Chrome or Edge as the Windows default browser. In the browser picker, select the tab that is playing audio and enable tab audio. Keep the selected tab and the Sound Relay capture page open. If the tab closes, start a new share to choose another tab.

## The link times out or stops playing

Keep Sound Relay open on the host PC. If a temporary tunnel cannot open or has ended, start sharing again and send the new link and password. If someone is already listening and sees **Reconnecting…**, leave the browser tab open while it retries. For frequent sharing, configure a relay with a stable address. [Relay setup](relay-setup.md)

## I need to report a problem

Include the Sound Relay version, Windows version, the sharing mode, and the steps that reproduce the issue. For browser playback, include the browser name and the numbers shown under **Connection details**. Remove private listening links, passwords, and personal information from screenshots and logs. [Report a bug](https://github.com/krxt-io/sound-relay-app/issues) · [Report a security issue](../SECURITY.md)
