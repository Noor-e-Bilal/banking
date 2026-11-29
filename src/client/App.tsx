import React from 'react';
import { SafeAreaView, ScrollView, Text } from 'react-native';
import { InternalTransferScreen } from './InternalTransferScreen';

export default function App() {
  return (
    <SafeAreaView style={{ flex: 1 }}>
      <ScrollView contentContainerStyle={{ padding: 16 }}>
        <Text style={{ fontSize: 24, fontWeight: '700', marginBottom: 16 }}>Banking RNW</Text>
        <InternalTransferScreen />
      </ScrollView>
    </SafeAreaView>
  );
}
