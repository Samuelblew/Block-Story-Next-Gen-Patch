# Iluminação dinâmica 0.5.0

Protótipo para o Block Story Steam build 26844523.

- F9 alterna a lanterna. A luz acompanha a câmera, considera a direção das superfícies e reserva raycasts para cada chunk próximo.
- F8 alterna o teste de sombras solares no terreno. O mod verifica a oclusão na direção do sol do jogo e reduz o canal de luz solar nos vértices atingidos. Para comparar, fique perto de uma parede alta durante o dia com F9 desligado.
- Ambos começam desligados. Ao desligar os efeitos, o plugin restaura os dados originais da malha.

O cálculo usa colisores carregados e prioriza até 20 chunks próximos. A lanterna tem alcance de 14 unidades. As sombras são locais e suas bordas dependem da geometria de cada malha. O log do BepInEx informa os vértices e chunks alcançados por cada efeito.

Para remover o protótipo, feche o jogo e retire DynamicLighting.dll de BepInEx/plugins.
