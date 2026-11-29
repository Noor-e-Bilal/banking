import React from 'react';
import { Modal, Pressable, Text, View } from 'react-native';
import type { StepUpChallenge } from './bankingClient';

type Props = {
  visible: boolean;
  challenge: StepUpChallenge | null;
  onApprove: () => void;
  onCancel: () => void;
};

export function StepUpModal({ visible, challenge, onApprove, onCancel }: Props) {
  return (
    <Modal visible={visible} transparent animationType="slide">
      <View style={{ flex: 1, backgroundColor: 'rgba(0,0,0,0.4)', justifyContent: 'center', padding: 24 }}>
        <View style={{ backgroundColor: 'white', borderRadius: 12, padding: 16, gap: 12 }}>
          <Text style={{ fontSize: 18, fontWeight: '600' }}>Step-up required</Text>
          <Text selectable>Challenge: {challenge?.challengeId}</Text>
          <Text selectable>Nonce: {challenge?.nonce}</Text>
          <Text selectable style={{ fontFamily: 'monospace', fontSize: 12 }}>
            {challenge?.canonicalPayload}
          </Text>
          <View style={{ flexDirection: 'row', gap: 12, justifyContent: 'flex-end' }}>
            <Pressable onPress={onCancel} style={{ padding: 10 }}>
              <Text>Cancel</Text>
            </Pressable>
            <Pressable onPress={onApprove} style={{ padding: 10, backgroundColor: '#111827', borderRadius: 8 }}>
              <Text style={{ color: 'white' }}>Sign & Retry</Text>
            </Pressable>
          </View>
        </View>
      </View>
    </Modal>
  );
}
