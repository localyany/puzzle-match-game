// Copyright (C) 2017 gamevanilla. All rights reserved.
// This code can only be used under the standard Unity Asset Store End User License Agreement,
// a copy of which is available at http://unity3d.com/company/legal/as_terms.

using UnityEngine;

namespace GameVanilla.Core
{
    /// <summary>
    /// This class manages the background music of the game.
    /// </summary>
    public class BackgroundMusic : MonoBehaviour
    {
        private const string MusicEnabledKey = "music_enabled";
        private const string MusicVolumeKey = "music_volume";
        private const float DefaultMusicVolume = 0.2f;

        private static BackgroundMusic instance;

        [SerializeField]
        private AudioClip musicClip;

        private AudioSource audioSource;
        private float lastPositiveMusicVolume = DefaultMusicVolume;

        /// <summary>
        /// Unity's Awake method.
        /// </summary>
        private void Awake()
        {
            if (instance != null)
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
            DontDestroyOnLoad(gameObject);

            audioSource = GetComponent<AudioSource>();
            if (audioSource != null)
            {
                if (musicClip != null)
                {
                    audioSource.clip = musicClip;
                }
                audioSource.loop = true;
                audioSource.playOnAwake = false;
            }
        }

        /// <summary>
        /// Unity's Start method.
        /// </summary>
        private void Start()
        {
            if (audioSource == null)
            {
                return;
            }

            if (!PlayerPrefs.HasKey(MusicVolumeKey))
            {
                PlayerPrefs.SetFloat(MusicVolumeKey, DefaultMusicVolume);
            }
            if (!PlayerPrefs.HasKey(MusicEnabledKey))
            {
                PlayerPrefs.SetInt(MusicEnabledKey, 1);
            }

            var savedVolume = PlayerPrefs.GetFloat(MusicVolumeKey, DefaultMusicVolume);
            lastPositiveMusicVolume = savedVolume > 0f ? savedVolume : DefaultMusicVolume;
            SetMusicVolume(savedVolume);
            SetMusicEnabled(PlayerPrefs.GetInt(MusicEnabledKey, 1) == 1);
            PlayerPrefs.Save();

            if (audioSource.clip != null && !audioSource.isPlaying)
            {
                audioSource.Play();
            }
        }

        public void SetMusicEnabled(bool musicEnabled)
        {
            PlayerPrefs.SetInt(MusicEnabledKey, musicEnabled ? 1 : 0);
            if (audioSource != null)
            {
                audioSource.mute = !musicEnabled;
                if (musicEnabled && audioSource.volume <= 0f)
                {
                    audioSource.volume = lastPositiveMusicVolume;
                    PlayerPrefs.SetFloat(MusicVolumeKey, lastPositiveMusicVolume);
                }
            }
            PlayerPrefs.Save();
        }

        public void SetMusicVolume(float volume)
        {
            volume = Mathf.Clamp01(volume);
            PlayerPrefs.SetFloat(MusicVolumeKey, volume);
            if (audioSource != null)
            {
                audioSource.volume = volume;
                if (volume > 0f)
                {
                    lastPositiveMusicVolume = volume;
                }
            }
            PlayerPrefs.Save();
        }

        public float GetMusicVolume()
        {
            return audioSource != null ? audioSource.volume : PlayerPrefs.GetFloat(MusicVolumeKey, DefaultMusicVolume);
        }
    }
}
