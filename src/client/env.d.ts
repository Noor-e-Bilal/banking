// Minimal ambient typing for Expo's public env vars.
// Expo inlines `process.env.EXPO_PUBLIC_*` at build time; Node's full types are not installed.
declare const process: {
  env: {
    EXPO_PUBLIC_API_BASE_URL?: string;
    [key: string]: string | undefined;
  };
};
